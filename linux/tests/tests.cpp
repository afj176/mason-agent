// Engine tests. Each test is a function; a failed check prints its location and the run exits non-zero.
#include <chrono>
#include <cmath>
#include <deque>
#include <fstream>
#include <iostream>
#include <regex>
#include <thread>
#include <csignal>
#include <fcntl.h>
#include <sys/wait.h>
#include <unistd.h>
#include <arpa/inet.h>
#include <netinet/in.h>
#include <poll.h>
#include <sys/socket.h>
#include <atomic>
#include <mutex>
#include <condition_variable>

#include "notes.hpp"
#include "palette.hpp"
#include "theme.hpp"
#include "gpu.hpp"
#include "generation.hpp"
#include "agent.hpp"
#include "live.hpp"
#include "../cli/terminal.hpp"
#include "keep.hpp"
#include "session_lock.hpp"
#include "trust.hpp"
#include "visuals.hpp"
#include "navigation.hpp"
#include "transfer.hpp"
#include "changes_card.hpp"
#include "review.hpp"
#include "browser.hpp"
#include "planning.hpp"
#include "chat.hpp"
#include "schedules.hpp"
#include "script.hpp"
#include <sys/stat.h>
#include "experiments.hpp"
#include "delivery.hpp"
#include "background.hpp"
#include "model_card.hpp"
#include "engine_devices.hpp"
#include "model_needs.hpp"
#include "preview.hpp"
#include "programs.hpp"
#include "network.hpp"
#include "bundles.hpp"
#include "browse.hpp"
#include "shell.hpp"
#include "sandbox.hpp"
#include "model_panels.hpp"
#include "models.hpp"
#include "model_memory.hpp"
#include "saved_prompts.hpp"
#include "scenes.hpp"
#include "catalogue.hpp"
#include "web.hpp"
#include "search_settings.hpp"
#include "access.hpp"
#include "asks.hpp"
#include "updates.hpp"
#include "policy.hpp"
#include "mcp.hpp"
#include "tools.hpp"
#include "abilities.hpp"
#include "helpers.hpp"
#include "gpu_lock.hpp"
#include "step_out.hpp"
#include "models_view.hpp"
#include "downloads.hpp"
#include "hub_header.hpp"
#include "file_mentions.hpp"
#include "edits.hpp"
#include "documents.hpp"
#include "hooks.hpp"
#include "json_schema.hpp"
#include "mcp_oauth.hpp"
#include "script.hpp"
#include "ignore.hpp"
#include "instructions.hpp"
#include "patch.hpp"
#include "patch_places.hpp"
#include "design.hpp"
#include "design_board.hpp"
#include "design_look.hpp"
#include "catalogue.hpp"
#include "written_calls.hpp"
#include "tool_failure.hpp"

using namespace mason;

static int failures = 0;
#define CHECK(...)                                                                                        \
    do {                                                                                                  \
        if (!(__VA_ARGS__)) {                                                                               \
            failures++;                                                                                   \
            std::cerr << "  FAILED " << __FILE__ << ":" << __LINE__ << "  " << #__VA_ARGS__ << "\n";        \
        }                                                                                                 \
    } while (0)
#define CHECK_THROWS(expression)                                                                          \
    do {                                                                                                  \
        bool threw = false;                                                                               \
        try { (void)(expression); } catch (const std::exception&) { threw = true; }                       \
        if (!threw) {                                                                                     \
            failures++;                                                                                   \
            std::cerr << "  FAILED " << __FILE__ << ":" << __LINE__ << "  expected an error: " << #expression << "\n"; \
        }                                                                                                 \
    } while (0)

/// A fresh project folder and data home for one test, removed afterwards.
struct Sandbox {
    fs::path base = fs::temp_directory_path() / ("mason-tests-" + new_id().substr(0, 12));
    fs::path project = base / "project", home = base / "home";
    Sandbox() {
        fs::create_directories(project);
        write("calc.py", "def add(a, b):\n    return a - b\n");
    }
    ~Sandbox() {
        SessionStore::flush();
        for (const fs::path& file : session_lock::held_in(home / "sessions")) session_lock::release(file);
        std::error_code ignored;
        fs::remove_all(base, ignored);
    }
    void write(const std::string& name, const std::string& content) const {
        fs::create_directories((project / name).parent_path());
        std::ofstream(project / name, std::ios::binary) << content;
    }
    std::string read(const std::string& name) const { return read_file(project / name); }
};

/// Replays fixed replies, like a model that always makes the same decisions.
struct ScriptedModel : ChatModel {
    std::deque<ModelReply> replies;
    std::vector<std::vector<ChatMessage>> seen;
    /// The names of the tools offered with each request.
    std::vector<std::vector<std::string>> seen_tools;
    /// The whole tool list of each request, as the bytes a server would get.
    std::vector<std::string> seen_tool_bytes;
    int window = 0;
    int context_window() override { return window; }
    /// Called at the start of each request, with its number, so a test can act while the "model" is busy.
    std::function<void(size_t)> on_request;
    int delay_ms = 0;
    std::string name() const override { return "scripted"; }
    ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) override {
        seen.push_back(messages);
        seen_tools.emplace_back();
        for (const ToolSpec& tool : tools) seen_tools.back().push_back(tool.name);
        json listed = json::array();
        for (const ToolSpec& tool : tools) listed.push_back({{"name", tool.name}, {"description", tool.description}, {"parameters", tool.parameters}});
        seen_tool_bytes.push_back(listed.dump());
        if (on_request) on_request(seen.size());
        for (int waited = 0; waited < delay_ms; waited += 10) {
            check_cancel(cancel);
            usleep(10 * 1000);
        }
        if (replies.empty()) throw Error("The script ran out of replies.");
        ModelReply reply = replies.front();
        replies.pop_front();
        if (!reply.text.empty() && on_text) on_text(reply.text);
        return reply;
    }
};
static ModelReply call(const std::string& name, const json& arguments) {
    ModelReply reply;
    reply.tool_calls.push_back({"call_" + new_id().substr(0, 6), name, arguments.dump()});
    return reply;
}
static ModelReply say(const std::string& text) {
    ModelReply reply;
    reply.text = text;
    return reply;
}
/// The calls a reply's text holds, for checks that need no more, and why one could not be read.
static std::vector<ToolCall> recover_tool_calls(const std::string& text, const std::vector<ToolSpec>& tools, const std::vector<std::pair<std::string, std::string>>& markers = {}, std::string* why = nullptr) {
    const WrittenCalls read = written_calls(text, tools, markers, false);
    if (why) *why = read.why;
    return read.calls;
}
static std::optional<ToolCall> recover_tool_call(const std::string& text, const std::vector<ToolSpec>& tools) {
    const std::vector<ToolCall> calls = recover_tool_calls(text, tools);
    return calls.empty() ? std::nullopt : std::make_optional(calls.front());
}

static void test_workspace() {
    {
        Sandbox tree;
        for (const auto& name : {"src/z.txt", "src/a.txt", "src/.env", "src/m.txt"}) tree.write(name, "");
        fs::create_symlink(tree.project / "src/z.txt", tree.project / "src/b.txt");
        const Workspace workspace(tree.project.string());
        const auto first = workspace.files("src", 2);
        CHECK(first.truncated && first.paths == (std::vector<std::string>{"src/a.txt", "src/m.txt"}));
        CHECK(!workspace.files("src", 3).truncated);
    }
    Sandbox box;
    Workspace workspace(box.project.string());
    CHECK_THROWS(workspace.resolve("../outside.txt"));
    CHECK_THROWS(workspace.resolve("/etc/passwd"));
    CHECK_THROWS(workspace.resolve(".env"));
    CHECK_THROWS(workspace.resolve("keys/id_rsa"));
    CHECK_THROWS(workspace.resolve(".git/config"));
    CHECK(workspace.resolve("src/new/file.cpp").string() == workspace.root() + "/src/new/file.cpp");

    // A link that leaves the project is refused and not listed.
    fs::create_directories(box.base / "outside");
    std::ofstream(box.base / "outside" / "note.txt") << "secret";
    fs::create_directory_symlink(box.base / "outside", box.project / "link");
    CHECK_THROWS(workspace.read("link/note.txt"));

    box.write("node_modules/x/index.js", "return a - b");
    // Listing and search skip what the project's ignore rules name (docs/design/harness-parity.md §1).
    box.write(".git/info/exclude", "node_modules/");
    const FileListing listing = workspace.files();
    CHECK(listing.paths == std::vector<std::string>{"calc.py"});
    const auto matches = workspace.search("RETURN A");
    CHECK(matches.size() == 1 && matches[0].path == "calc.py" && matches[0].line == 2);

    // An executable script keeps its permissions when it is rewritten.
    box.write("run.sh", "#!/bin/sh\necho one\n");
    fs::permissions(box.project / "run.sh", fs::perms::owner_all);
    workspace.write("run.sh", "#!/bin/sh\necho two\n");
    CHECK((fs::status(box.project / "run.sh").permissions() & fs::perms::owner_exec) != fs::perms::none);

    // The new-session suggestions name a real file of the project.
    using Starters = std::vector<std::string>;
    CHECK(starter_suggestions(box.project.string()) == Starters{"Explain this project", "Find bugs in calc.py", "Add tests for calc.py"});
    box.write("app.py", "print('hi')\n");
    CHECK(starter_suggestions(box.project.string())[1] == "Find bugs in app.py");
    box.write("index.html", "<h1>Hi</h1>\n");
    CHECK(starter_suggestions(box.project.string()) == Starters{"Explain this project", "Find bugs in index.html", "Add a dark mode"});
    fs::create_directories(box.base / "empty");
    CHECK(starter_suggestions((box.base / "empty").string()) == Starters{"Explain this project", "Find likely bugs", "Add tests for the main code"});
}

static void test_diff() {
    std::string joined;
    for (const DiffLine& row : diff_lines(std::string("a\nb\nc\n"), "a\nB\nc\n")) joined += std::string(1, row.kind) + row.text + "|";
    CHECK(joined == " a|-b|+B| c|");
    CHECK(diff_counts(std::nullopt, "x\ny").added == 2);
    CHECK(diff_counts(std::string("same\n"), "same\n").added == 0);
}

static void test_stream_and_endpoint() {
    StreamAssembler assembler;
    CHECK(assembler.feed(R"(data: {"choices":[{"delta":{"content":"Hel"}}]})") == "Hel");
    CHECK(assembler.feed(R"(data: {"choices":[{"delta":{"content":"lo"}}]})") == "lo");
    assembler.feed(R"(data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"read_file","arguments":"{\"pa"}}]}}]})");
    assembler.feed(R"(data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"th\":\"calc.py\"}"}}]},"finish_reason":"tool_calls"}]})");
    assembler.feed(R"(data: {"choices":[],"usage":{"prompt_tokens":42}})");
    CHECK(assembler.feed("data: [DONE]").empty());
    const ModelReply reply = assembler.finish();
    CHECK(reply.text == "Hello");
    CHECK(reply.tool_calls.size() == 1 && reply.tool_calls[0].id == "c1" && reply.tool_calls[0].name == "read_file" && reply.tool_calls[0].arguments == R"({"path":"calc.py"})");
    CHECK(reply.prompt_tokens == 42);
    StreamAssembler failing;
    CHECK_THROWS(failing.feed(R"(data: {"error":{"message":"context too long"}})"));

    CHECK(validated_endpoint("http://localhost:8080/v1") == "http://127.0.0.1:8080/");
    CHECK(validated_endpoint("http://127.0.0.1:1234") == "http://127.0.0.1:1234/");
    CHECK_THROWS(validated_endpoint("https://api.example.com/v1"));
    CHECK_THROWS(validated_endpoint("http://user:pw@127.0.0.1:8080"));
    CHECK_THROWS(validated_endpoint("http://127.0.0.1:8080/other"));
    CHECK_THROWS(validated_endpoint("http://127.0.0.1.evil.example:8080"));
}

static void test_recovery() {
    const auto& tools = Agent::tools();
    const auto fenced = recover_tool_call("I'll fix it.\n```json\n{\n  \"name\": \"edit_file\",\n  \"arguments\": {\"path\": \"calc.py\", \"old_text\": \"a - b\", \"new_text\": \"a + b\"}\n}\n```\nThen run it.", tools);
    CHECK(fenced && fenced->name == "edit_file" && json::parse(fenced->arguments)["new_text"] == "a + b");
    const auto tagged = recover_tool_call("<tool_call>\n{\"name\": \"read_file\", \"arguments\": {\"path\": \"a.txt\"}}\n</tool_call>", tools);
    CHECK(tagged && tagged->name == "read_file");
    const auto nested = recover_tool_call(R"({"function": {"name": "run_shell", "arguments": "{\"command\": \"ls\"}"}})", tools);
    CHECK(nested && json::parse(nested->arguments)["command"] == "ls");
    CHECK(!recover_tool_call("```json\n{\"name\": \"launch_rocket\", \"arguments\": {}}\n```", tools));
    CHECK(!recover_tool_call("```python\nprint(1)\n```\nDone.", tools));
    CHECK(!recover_tool_call("The config is {\"name\": \"edit_file\"} in prose.", tools));
}

static void test_agent_edit_undo() {
    Sandbox box;
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root());
    ScriptedModel model;
    model.replies = {call("read_file", {{"path", "calc.py"}}), call("edit_file", {{"path", "calc.py"}, {"old_text", "return a - b"}, {"new_text", "return a + b"}}), say("Fixed add.")};
    std::vector<ApprovalRequest> asked;
    Agent agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request); return true; }, [](const AgentEvent&) {});
    agent.run(session, "Fix add");
    CHECK(session.state == "Completed");
    CHECK(asked.size() == 1 && asked[0].tool == "edit_file" && asked[0].detail.find("+     return a + b") != std::string::npos);
    CHECK(box.read("calc.py") == "def add(a, b):\n    return a + b\n");
    CHECK(session.turns.back().answer == "Fixed add.");
    CHECK(session.activities.size() == 2 && session.activities[1].state == "completed");
    CHECK(model.seen[1].back().content.find("2\t    return a - b") != std::string::npos);

    auto undone = Agent::undo_latest(session, store);
    CHECK(undone && undone->restored == std::vector<std::string>{"calc.py"});
    CHECK(box.read("calc.py") == "def add(a, b):\n    return a - b\n");
    auto redone = Agent::undo_latest(session, store, true);
    CHECK(redone && redone->restored == std::vector<std::string>{"calc.py"});
    CHECK(box.read("calc.py") == "def add(a, b):\n    return a + b\n");

    // A reloaded store has the same session, and the undo note travels with the next request.
    SessionStore reloaded(box.home);
    CHECK(reloaded.sessions().size() == 1 && reloaded.sessions()[0].turns.size() == 1 && !reloaded.sessions()[0].pending_note.empty());
    CHECK(reloaded.sessions()[0].turns[0].changes[0].before == std::optional<std::string>("def add(a, b):\n    return a - b\n"));
}

static void test_agent_refusals() {
    Sandbox box;
    SessionStore store(box.home);
    const json edit = {{"path", "calc.py"}, {"old_text", "return a - b"}, {"new_text", "return a + b"}};

    Session declined = store.create(box.project.string());
    ScriptedModel first;
    first.replies = {call("edit_file", edit), say("Not changed.")};
    Agent(store, first, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {}).run(declined, "Fix add");
    CHECK(declined.activities.back().state == "denied");

    Session read_only = store.create(box.project.string(), Permission::ReadOnly);
    ScriptedModel second;
    second.replies = {call("edit_file", edit), call("run_shell", {{"command", "touch made"}}), say("I can only read.")};
    bool asked = false;
    Agent(store, second, [&](const ApprovalRequest&) { asked = true; return true; }, [](const AgentEvent&) {}).run(read_only, "Fix add");
    CHECK(!asked);
    CHECK(read_only.activities.size() == 2 && read_only.activities[0].state == "failed" && read_only.activities[1].state == "failed");
    CHECK(box.read("calc.py") == "def add(a, b):\n    return a - b\n");
    CHECK(!fs::exists(box.project / "made"));

    // An ambiguous edit is rejected with guidance the model can act on.
    box.write("twice.py", "x = 1\nx = 1\n");
    Session ambiguous = store.create(box.project.string(), Permission::WorkspaceEdits);
    ScriptedModel third;
    third.replies = {call("edit_file", {{"path", "twice.py"}, {"old_text", "x = 1"}, {"new_text", "x = 2"}}), say("Could not.")};
    Agent(store, third, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(ambiguous, "Change x");
    CHECK(ambiguous.activities.back().state == "failed");
    CHECK(third.seen[1].back().content.find("matches 2 places") != std::string::npos);

    // A user edit made after the request is left alone by undo.
    Session edits = store.create(box.project.string(), Permission::WorkspaceEdits);
    ScriptedModel fourth;
    fourth.replies = {call("write_file", {{"path", "notes.txt"}, {"content", "one\n"}}), say("Done.")};
    Agent(store, fourth, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {}).run(edits, "Add notes");
    box.write("notes.txt", "mine\n");
    auto undone = Agent::undo_latest(edits, store);
    CHECK(undone && undone->skipped == std::vector<std::string>{"notes.txt"} && box.read("notes.txt") == "mine\n");
}

static void test_commands_and_rules() {
    Sandbox box;
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
    int asked = 0;
    std::optional<std::string> offered;
    auto run = [&](const char* request) {
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "echo hello world"}}), say("Ran it.")};
        Agent(store, model, [&](const ApprovalRequest& request) { asked++; offered = request.offer; return true; }, [](const AgentEvent&) {}).run(session, request);
    };
    run("Say hello");
    CHECK(asked == 1);
    CHECK(session.activities.back().state == "completed" && session.activities.back().result.find("hello") != std::string::npos);
    CHECK(offered == "echo hello");
    ApprovalRules rules(store.home(), session.workspace);
    rules.add("run_shell", "echo hello");
    run("Again");
    CHECK(asked == 1);  // the saved rule answered the second prompt

    // A stopped request leaves a conversation the model can continue.
    Session cut;
    cut.messages = {{"user", "go", {}, ""}, {"assistant", "", {{"a", "read_file", "{}"}, {"b", "read_file", "{}"}}, ""}, {"tool", "ok", {}, "a"}};
    Agent::close_open_calls(cut);
    CHECK(cut.messages.size() == 4 && cut.messages[3].tool_call_id == "b");
}

/// Model server logs stay bounded, as on Windows and macOS: old logs are pruned (a running server's is kept) and a
/// running program's log is cut back while it keeps appending.
static void test_model_logs() {
    Sandbox box;
    const fs::path servers = box.base / "model-servers";
    fs::create_directories(servers);
    for (int i = 0; i < 12; i++) {
        const fs::path log = servers / ("mason-old" + std::to_string(100 + i) + ".log");
        std::ofstream(log) << "line\n";
        std::ofstream(servers / ("mason-old" + std::to_string(100 + i) + ".json")) << "{}";
        fs::last_write_time(log, fs::file_time_type::clock::now() - std::chrono::minutes(100 - i));
    }
    std::ofstream(servers / "mason-old100.run") << "";  // the oldest is still running
    shell::prune_server_logs(servers, 10);
    CHECK(fs::exists(servers / "mason-old100.log"));
    CHECK(!fs::exists(servers / "mason-old101.log") && !fs::exists(servers / "mason-old101.json"));
    CHECK(fs::exists(servers / "mason-old111.log") && fs::exists(servers / "mason-old102.log"));

    // A real program appending to its log; the watcher cuts it every tick past 200 KB.
    const fs::path log = box.base / "running.log";
    const int pid = shell::spawn_owned({"/bin/sh", "-c", "i=0; while [ $i -lt 6000 ]; do printf 'line %d %0200d\n' $i 0; i=$((i+1)); done; sleep 1"},
                                       log, shell::LogCap{200'000, 50'000, 1});
    const fs::path second = box.base / "held.log";
    const int held = shell::spawn_owned({"/bin/sh", "-c", "sleep 60"}, second);
    for (int i = 0; i < 200 && shell::is_running(pid); i++) std::this_thread::sleep_for(std::chrono::milliseconds(100));
    const std::string text = read_file(log);
    CHECK(text.find('\0') == std::string::npos);  // the program carried on at the new end
    CHECK(text.rfind("[Mason kept the newest", 0) == 0);
    CHECK(text.find("line 5999 ") != std::string::npos);
    CHECK(fs::file_size(log) < 260'000);
    // A running program's log is never pruned.
    std::this_thread::sleep_for(std::chrono::milliseconds(300));
    shell::prune_server_logs(box.base, 0);
    CHECK(fs::exists(second));
    shell::stop_owned(held);
    // Once it has stopped, its log is pruned like any other.
    for (int i = 0; i < 50 && shell::is_running(held); i++) std::this_thread::sleep_for(std::chrono::milliseconds(100));
    shell::prune_server_logs(box.base, 0);
    CHECK(!fs::exists(second));
}

static void test_shell() {
    Sandbox box;
    Workspace workspace(box.project.string());
    const CommandResult plain = shell::run("echo out; echo err 1>&2; exit 3", workspace, false);
    CHECK(plain.exit_code == 3 && plain.output.find("out") != std::string::npos && plain.output.find("err") != std::string::npos);

    // A command past its deadline is stopped together with what it started, promptly.
    const auto started = std::chrono::steady_clock::now();
    const CommandResult hung = shell::run("echo before; sleep 30 & sleep 30; echo after", workspace, false, 1);
    const double elapsed = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
    CHECK(hung.timed_out && hung.output.find("before") != std::string::npos && hung.output.find("after") == std::string::npos);
    CHECK(elapsed < 8);

    // A background program left behind does not keep the command from returning.
    const auto quick = std::chrono::steady_clock::now();
    const CommandResult detached = shell::run("sleep 30 & echo started", workspace, false, 20);
    CHECK(detached.exit_code == 0 && detached.output.find("started") != std::string::npos);
    CHECK(std::chrono::duration<double>(std::chrono::steady_clock::now() - quick).count() < 5);

    const CommandResult big = shell::run("head -c 200000 /dev/zero | tr '\\0' 'x'", workspace, false);
    CHECK(big.truncated && big.output.size() < 70000);
}

static void test_sandbox() {
    Sandbox box;
    Workspace workspace(box.project.string());
    if (!shell::sandbox_available()) {
        std::cerr << "  note: bubblewrap cannot create a sandbox here; checking that Auto refuses to run instead.\n";
        CHECK_THROWS(shell::run("touch made", workspace, true));
        CHECK(!fs::exists(box.project / "made"));
        return;
    }
    const CommandResult inside = shell::run("echo hello > inside.txt && cat inside.txt", workspace, true);
    CHECK(inside.exit_code == 0 && inside.output.find("hello") != std::string::npos && fs::exists(box.project / "inside.txt"));

    const fs::path outside = fs::path(home_dir()) / ("mason-sandbox-outside-" + new_id().substr(0, 8));
    const CommandResult escape = shell::run("echo leaked > '" + outside.string() + "'", workspace, true);
    CHECK(escape.exit_code != 0 && !fs::exists(outside));

    const CommandResult network = shell::run("getent hosts example.com || (command -v curl >/dev/null && curl -m 5 -s -o /dev/null https://example.com)", workspace, true);
    CHECK(network.exit_code != 0);

    const CommandResult temporary = shell::run("f=$(mktemp) && echo ok > \"$f\" && cat \"$f\"", workspace, true);
    CHECK(temporary.exit_code == 0 && temporary.output.find("ok") != std::string::npos);

    // A credential folder that exists is hidden from sandboxed commands.
    const fs::path ssh = fs::path(home_dir()) / ".ssh";
    const bool created = !fs::exists(ssh);
    if (created) fs::create_directories(ssh);
    std::ofstream(ssh / "mason-test-key") << "private";
    const CommandResult secrets = shell::run("cat ~/.ssh/mason-test-key", workspace, true);
    CHECK(secrets.exit_code != 0 && secrets.output.find("private") == std::string::npos);
    fs::remove(ssh / "mason-test-key");
    if (created) fs::remove(ssh);

    const auto started = std::chrono::steady_clock::now();
    const CommandResult hung = shell::run("sleep 30", workspace, true, 1);
    CHECK(hung.timed_out && std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count() < 8);
}

static void test_sha_and_models() {
    Sha256 empty;
    CHECK(empty.hex() == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    Sha256 abc;
    abc.update("abc", 3);
    CHECK(abc.hex() == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    std::string text;
    for (int i = 0; i < 1000; i++) text += "mason agent ";
    Sha256 whole, pieces;
    whole.update(text.data(), text.size());
    size_t offset = 0;
    for (size_t size : {1u, 63u, 64u, 65u, 1000u, 7u}) { pieces.update(text.data() + offset, size); offset += size; }
    pieces.update(text.data() + offset, text.size() - offset);
    CHECK(whole.hex() == pieces.hex());

    // Model files are classified and never hidden.
    Sandbox box;
    const fs::path root = box.base / "models";
    for (const char* name : {"coder/Qwen-Coder-Q4_K_M.gguf", "vision/Seer-Q8_0.gguf", "vision/mmproj-Seer-f16.gguf", "search/nomic-embed-text-Q8.gguf", "split/Big-00001-of-00002.gguf", "split/Big-00002-of-00002.gguf", "tiny/stub.gguf"}) {
        fs::create_directories((root / name).parent_path());
        std::ofstream(root / name, std::ios::binary) << std::string(std::string(name).find("stub") != std::string::npos ? 10 : 1'100'000, 'x');
    }
    const std::vector<LocalModel> models = scan_models({{ModelFolder::Kind::Added, "Test", root}});
    std::vector<std::string> names, roles;
    for (const LocalModel& model : models) { names.push_back(model.name); roles.push_back(model.role()); CHECK(!model.verdict().empty()); }
    CHECK(names == (std::vector<std::string>{"Big-00001-of-00002", "Qwen-Coder-Q4_K_M", "Seer-Q8_0", "mmproj-Seer-f16", "nomic-embed-text-Q8", "stub"}));
    CHECK(roles == (std::vector<std::string>{"coding", "coding", "vision", "projector", "embeddings", "coding"}));
    // What a model takes on the disk: its own file and the image reader that goes with it, which two builds share.
    CHECK(models[2].bytes == 1'100'000 && models[2].on_disk() == 2'200'000 && fs::path(models[2].reader).filename() == "mmproj-Seer-f16.gguf");
    CHECK(models[1].on_disk() == models[1].bytes && models[3].on_disk() == models[3].bytes && models[4].on_disk() == models[4].bytes);
    fs::copy_file(root / "vision/Seer-Q8_0.gguf", root / "vision/Seer-Q4_K_M.gguf");
    const std::vector<LocalModel> both = scan_models({{ModelFolder::Kind::Added, "Test", root / "vision"}});
    CHECK(both.size() == 3 && both[0].on_disk() == 2'200'000 && both[1].on_disk() == 2'200'000 && together({&both[0], &both[1]}) == 3'300'000);
    CHECK(model_panels::held(both, companion_files(both)).bytes == 3'300'000 && model_panels::runnable_sizes(both, companion_files(both)).size() == 2);
    // A file that can't run stays in the list and says why.
    CHECK(models.back().name == "stub" && !models.back().startable() && !models.back().problem.empty() && models.back().verdict() == models.back().problem);

    HubRepository repository{"a/b", std::string(40, 'a'), "mit", false, {{"m-Q8_0.gguf", 400LL << 30, ""}, {"m-Q4_K_M.gguf", 1 << 20, ""}, {"mmproj-Q8_0.gguf", 1 << 20, ""}}};
    const auto pick = repository.suggested(8LL << 30);
    CHECK(pick && pick->file == "m-Q4_K_M.gguf");
    CHECK(!repository.suggested(1 << 20));
    CHECK(HubBuild{"x.Q5_K_M.gguf", 1, ""}.quant() == "Q5_K_M");
    CHECK(memory_budget_bytes() > 0);

    auto hub = [](const char* id, std::vector<std::string> tags, const char* task) { return HubModel{id, 1, 0, std::move(tags), task, false}; };
    CHECK(starts_with(hub("Qwen/Coder-GGUF", {"gguf"}, "text-generation").verdict(), "Coding agent · GGUF"));
    CHECK(starts_with(hub("a/sdxl", {}, "text-to-image").verdict(), "Not used by the agent"));
    CHECK(hub("a/coder", {"safetensors"}, "text-generation").verdict().find("look for a GGUF build") != std::string::npos);
    CHECK(starts_with(hub("nomic/embed-GGUF", {"gguf"}, "feature-extraction").verdict(), "Not used by the agent"));
    CHECK_THROWS(hub_inspect("../etc"));
}

/// A small real GGUF: chosen metadata as llama.cpp writes it (little-endian), a list of tensors, and a sparse file as
/// long as the tensors say.
struct GgufHeader {
    std::string body, list;
    uint64_t count = 0, tensors = 0, data = 0;
    template <typename T>
    static void put(std::string& out, T value) { out.append(reinterpret_cast<const char*>(&value), sizeof value); }
    static void put_text(std::string& out, const std::string& text) { put<uint64_t>(out, text.size()); out += text; }
    GgufHeader& text(const std::string& key, const std::string& value) {
        put_text(body, key); put<uint32_t>(body, 8); put_text(body, value); count++;
        return *this;
    }
    GgufHeader& u32(const std::string& key, uint32_t value) {
        put_text(body, key); put<uint32_t>(body, 4); put<uint32_t>(body, value); count++;
        return *this;
    }
    /// A string array, like a tokenizer's vocabulary, which the reader must skip.
    GgufHeader& words(const std::string& key, size_t length) {
        put_text(body, key); put<uint32_t>(body, 9); put<uint32_t>(body, 8); put<uint64_t>(body, length);
        for (size_t i = 0; i < length; i++) put_text(body, "w" + std::to_string(i));
        count++;
        return *this;
    }
    /// One tensor of `bytes` bytes, right after the last one. Its type is one byte for each value unless given.
    GgufHeader& tensor(const std::string& name, uint64_t bytes, uint32_t type = 24, uint64_t elements = 0) {
        data = (data + 31) / 32 * 32;
        put_text(list, name); put<uint32_t>(list, 1); put<uint64_t>(list, elements ? elements : bytes); put<uint32_t>(list, type); put<uint64_t>(list, data);
        data += bytes; tensors++;
        return *this;
    }
    std::string header(uint32_t magic = 0x46554747) const {
        std::string out;
        put<uint32_t>(out, magic); put<uint32_t>(out, 3); put<uint64_t>(out, tensors); put<uint64_t>(out, count);
        return out + body + list;
    }
    /// Where the tensors begin: the first multiple of 32 after the list.
    uint64_t start() const { return (header().size() + 31) / 32 * 32; }
    /// The whole file, as long as its tensors need. `shorter` leaves that many bytes off its end.
    int64_t save(const fs::path& file, uint32_t magic = 0x46554747, int64_t shorter = 0) const {
        const int64_t size = static_cast<int64_t>(start() + data) - shorter;
        fs::create_directories(file.parent_path());
        std::ofstream(file, std::ios::binary) << header(magic);
        fs::resize_file(file, static_cast<uintmax_t>(size));
        return size;
    }
    /// A file of about `size` bytes with one tensor that fills it.
    void write(const fs::path& file, int64_t size, uint32_t magic = 0x46554747) const {
        GgufHeader whole = *this;
        whole.tensor("blk.0.weight", 0);
        const uint64_t start = whole.start();
        whole = *this;
        whole.tensor("blk.0.weight", static_cast<uint64_t>(std::max<int64_t>(0, size - static_cast<int64_t>(start)))).save(file, magic);
    }
};

static void test_model_memory() {
    Sandbox box;
    const fs::path root = box.base / "models";
    const int64_t GiB = 1LL << 30;

    GgufHeader loop;
    const std::string prefix = "inkling2_loop.";
    loop.text("general.architecture", "inkling2_loop").u32(prefix+"block_count", 24)
        .u32(prefix+"loop.start", 6).u32(prefix+"loop.end", 18).u32(prefix+"loop.count", 3)
        .u32(prefix+"attention.sliding_window", 1024).u32(prefix+"attention.key_length", 128);
    for (bool mask : {false, true}) {
        GgufHeader::put_text(loop.body, prefix + (mask ? "attention.sliding_window_pattern" : "attention.head_count_kv"));
        GgufHeader::put<uint32_t>(loop.body, 9);
        GgufHeader::put<uint32_t>(loop.body, mask ? 7 : 4);
        GgufHeader::put<uint64_t>(loop.body, 24);
        for (int i = 1; i <= 24; ++i) {
            if (mask) GgufHeader::put<uint8_t>(loop.body, i % 6 != 0);
            else GgufHeader::put<uint32_t>(loop.body, 8);
        }
        loop.count++;
    }
    loop.write(root / "loop.gguf", 4096);
    const auto inkling_profile = read_gguf_profile(root / "loop.gguf");
    CHECK(inkling_profile.kv_bytes_per_token == 32768);
    CHECK(inkling_profile.workspace_bytes == 1.25 * kGiB + 320 * 1048576);

    GgufHeader alternate;
    alternate.text("general.architecture", "alternating").u32("alternating.block_count", 24)
        .u32("alternating.expert_count", 32).u32("alternating.attention.sliding_window", 1024)
        .u32("alternating.attention.key_length", 128).u32("alternating.attention.head_count_kv", 8);
    GgufHeader::put_text(alternate.body, "alternating.attention.sliding_window_pattern");
    GgufHeader::put<uint32_t>(alternate.body, 9);
    GgufHeader::put<uint32_t>(alternate.body, 7);
    GgufHeader::put<uint64_t>(alternate.body, 24);
    for (int i = 1; i <= 24; ++i) GgufHeader::put<uint8_t>(alternate.body, i % 6 != 0);
    alternate.count++;
    alternate.write(root / "alternate.gguf", 4096);
    auto mixed = read_gguf_profile(root / "alternate.gguf");
    mixed.tensors.reset();  // by the file's size, as for a list that can't be read
    CHECK(mixed.kv_bytes_per_token == 16384 && mixed.window_bytes == 160 * 1048576 && mixed.experts);
    const auto quant = configured(mixed, {"q8_0", 12});
    CHECK(quant.weight_bytes == mixed.weight_bytes / 2 && quant.kv_bytes_per_token == 4352);
    const auto log = root / "fit.json";
    mixed.weight_bytes = 5 * kGiB;
    mixed.max_context = 32768;
    mixed.context_declared = true;
    learn_fit(log, 16384, 6);
    load_fit(mixed, log);
    CHECK(!mixed.evidence(16384).empty() && assess(mixed, {}, 16384).high_gib > 7);
    learn_fit(log, 16384, 6.1);
    load_fit(mixed, log);
    CHECK(assess(mixed, {}, 16384).high_gib < 7 && assess(mixed, {}, 32768).high_gib > 7);
    learn_fit(log, 16384, 8);
    load_fit(mixed, log);
    CHECK(assess(mixed, {}, 16384).high_gib > 7);

    // KV per token = layers × KV heads × (key + value length) × 2 bytes; the key length defaults to width ÷ heads.
    GgufHeader().text("general.architecture", "qwen2").u32("qwen2.block_count", 28).u32("qwen2.attention.head_count", 28).u32("qwen2.attention.head_count_kv", 4)
        .u32("qwen2.embedding_length", 3584).u32("qwen2.context_length", 32768).words("tokenizer.ggml.tokens", 2000).write(root / "coder/Coder-7B-Q4_K_M.gguf", 4 * GiB);
    MemoryProfile qwen = read_gguf_profile(root / "coder/Coder-7B-Q4_K_M.gguf");
    CHECK(qwen.estimated() && qwen.architecture == "qwen2");
    CHECK(qwen.kv_bytes_per_token == 28.0 * 4 * (128 + 128) * 2);
    CHECK(qwen.workspace_bytes == 1.25 * kGiB && qwen.weight_bytes == 4.0 * GiB);
    CHECK(qwen.max_context == 32768 && qwen.context_declared);
    qwen.tensors.reset();  // the estimate by the file's size; the one by its tensors has its own tests

    GgufHeader().text("general.architecture", "llama").u32("llama.block_count", 32).u32("llama.attention.head_count", 32).u32("llama.attention.head_count_kv", 8)
        .u32("llama.embedding_length", 4096).u32("llama.attention.key_length", 256).u32("llama.attention.value_length", 128).write(root / "llama/l.gguf", 100);
    const MemoryProfile llama = read_gguf_profile(root / "llama/l.gguf");
    CHECK(llama.kv_bytes_per_token == 32.0 * 8 * (256 + 128) * 2);
    CHECK(!llama.context_declared && llama.max_context == 4096 && llama.context_cap() == 32768);

    // Qwen 3.5 hybrid: only every fourth trunk layer keeps a KV cache; the recurrent layers add a fixed state.
    GgufHeader().text("general.architecture", "qwen35").u32("qwen35.block_count", 40).u32("qwen35.attention.head_count", 16).u32("qwen35.attention.head_count_kv", 2)
        .u32("qwen35.embedding_length", 4096).u32("qwen35.attention.key_length", 256).u32("qwen35.attention.value_length", 256).u32("qwen35.full_attention_interval", 4)
        .u32("qwen35.ssm.state_size", 128).u32("qwen35.ssm.inner_size", 4096).u32("qwen35.ssm.group_count", 16).u32("qwen35.ssm.conv_kernel", 4).u32("qwen35.ssm.time_step_rank", 32)
        .u32("qwen35.context_length", 262144).write(root / "hybrid/h.gguf", 100);
    const MemoryProfile hybrid = read_gguf_profile(root / "hybrid/h.gguf");
    CHECK(hybrid.estimated());
    CHECK(hybrid.kv_bytes_per_token == 10.0 * 2 * 512 * 2);
    CHECK(hybrid.workspace_bytes == 1.25 * kGiB + 30.0 * (128 * 4096 + 3 * (4096 + 2 * 16 * 128)) * 4 * 2);
    CHECK(hybrid.basis.find("10 full-attention + 30 recurrent") != std::string::npos);

    // An architecture without an estimate keeps its declared context and its weights.
    GgufHeader().text("general.architecture", "nomic-bert").u32("nomic-bert.context_length", 8192).write(root / "embed/nomic-embed-text.gguf", 2 * GiB);
    const MemoryProfile bert = read_gguf_profile(root / "embed/nomic-embed-text.gguf");
    CHECK(bert.unknown == "GGUF attention metadata is insufficient for a fit estimate.");
    CHECK(bert.max_context == 8192 && bert.context_declared && bert.weight_bytes == 2.0 * GiB && bert.architecture == "nomic-bert");

    // Not a GGUF: no claim, but the size on disk is still known.
    GgufHeader().write(root / "bad/bad.gguf", 4096, 0x12345678);
    const MemoryProfile bad = read_gguf_profile(root / "bad/bad.gguf");
    CHECK(!bad.estimated() && bad.weight_bytes == 4096 && bad.unknown.find("could not be read safely") != std::string::npos);

    // A split GGUF weighs all its parts.
    GgufHeader().text("general.architecture", "llama").u32("llama.block_count", 2).u32("llama.attention.head_count", 2).u32("llama.embedding_length", 64)
        .write(root / "split/Big-00001-of-00002.gguf", 3 * GiB);
    std::ofstream(root / "split/Big-00002-of-00002.gguf", std::ios::binary) << "x";
    fs::resize_file(root / "split/Big-00002-of-00002.gguf", static_cast<uintmax_t>(2 * GiB));
    CHECK(gguf_parts(root / "split/Big-00001-of-00002.gguf").size() == 2);
    CHECK(read_gguf_profile(root / "split/Big-00001-of-00002.gguf").weight_bytes == 5.0 * GiB);
    CHECK(gguf_total_bytes(root / "coder/Coder-7B-Q4_K_M.gguf") == 4 * GiB);

    // A Hugging Face cache: a model's name under snapshots/ is a link to the stored file in blobs/, sometimes through a
    // second link to a store the repositories share. The Trash takes the stored file too, or nothing is freed.
    {
        const fs::path hub = fs::canonical(root) / "hub", repo = hub / "models--acme--Nova-GGUF", snapshot = repo / "snapshots" / std::string(40, 'a');
        fs::create_directories(snapshot);
        fs::create_directories(repo / "blobs");
        fs::create_directories(hub / "blobs/ab");
        std::ofstream(repo / "blobs/one") << "x";
        std::ofstream(hub / "blobs/ab/two") << "x";
        std::ofstream(snapshot / "README.md") << "Nova";
        fs::create_symlink("../../blobs/one", snapshot / "Nova-Q4_K_M.gguf");
        fs::create_symlink("../../blobs/ab/two", repo / "blobs/two");
        fs::create_symlink("../../blobs/two", snapshot / "Nova-Q8_0.gguf");
        const auto takes = [](const fs::path& path, bool folder = false) { return trash_paths(LocalModel{"Nova", path.string(), 1, "test", folder}); };
        CHECK(takes(snapshot / "Nova-Q4_K_M.gguf") == (std::vector<fs::path>{snapshot / "Nova-Q4_K_M.gguf", repo / "blobs/one"}));
        CHECK(takes(snapshot / "Nova-Q8_0.gguf") == (std::vector<fs::path>{snapshot / "Nova-Q8_0.gguf", repo / "blobs/two", hub / "blobs/ab/two"}));
        CHECK(takes(repo / "blobs/one") == (std::vector<fs::path>{repo / "blobs/one"}));
        // A folder of Transformers weights: what its links keep outside it goes too; what is in it goes with it.
        CHECK(takes(snapshot, true) == (std::vector<fs::path>{snapshot, repo / "blobs/one", repo / "blobs/two", hub / "blobs/ab/two"}));
    }

    // Transformers folders: FP16 serving weights from the safetensors headers, KV from config.json.
    const fs::path folder = root / "hf/tiny";
    fs::create_directories(folder);
    write_file_atomic(folder / "config.json", R"({"model_type":"llama","num_hidden_layers":2,"num_attention_heads":4,"num_key_value_heads":2,"hidden_size":64,"max_position_embeddings":8192,"vocab_size":1000})");
    {
        const std::string header = R"({"w":{"dtype":"F32","shape":[2,3],"data_offsets":[0,24]},"__metadata__":{"format":"pt"}})";
        std::string file;
        GgufHeader::put<uint64_t>(file, header.size());
        file += header + std::string(24, '\0');
        std::ofstream(folder / "model.safetensors", std::ios::binary) << file;
    }
    const MemoryProfile tiny = read_transformers_profile(folder);
    CHECK(tiny.estimated() && tiny.weight_bytes == 12 && tiny.kv_bytes_per_token == 2.0 * 2 * 2 * 16 * 2 && tiny.workspace_per_token == 64.0 * 12 + 4000);
    CHECK(tiny.max_context == 8192 && tiny.context_declared && tiny.architecture == "llama");

    // Fit: 4 GiB of weights with 8.2 of 12 GiB free, 0.6 GiB kept spare.
    MemoryReading gpu{"NVIDIA GeForce RTX 4070", 8.2 * kGiB, 12.0 * kGiB, true};
    CHECK(gpu.label() == "RTX 4070 · 8.2 GiB free");
    FitAssessment at16 = assess(qwen, gpu, 16384);
    CHECK(at16.fit == Fit::Likely && at16.label() == "Likely fits");
    CHECK(std::abs(at16.low_gib - 6.125) < 1e-9 && std::abs(at16.high_gib - (4 * 1.12 + 0.875 * 1.15 + 1.25 * 1.5)) < 1e-9 && std::abs(at16.spare_gib - 0.6) < 1e-9);
    CHECK(fit_detail(at16, qwen, false) == "6.1–7.4 GiB at 16K · 0.6 GiB kept spare. An estimate, not a guarantee.");
    CHECK(assess(qwen, gpu, 32768).fit == Fit::Tight);
    CHECK(assess(qwen, gpu, 65536).tokens == 32768);  // never more than the model holds
    MemoryProfile big = qwen;
    big.weight_bytes = 7.9 * kGiB;
    const FitAssessment over = assess(big, gpu, 2048);
    CHECK(over.fit == Fit::TooLarge && !over.lower_bound && over.label() == "Too large for free memory");
    CHECK(fit_detail(over, big, false).find("more than the 8.2 GiB free.") != std::string::npos);
    CHECK(assess(qwen, MemoryReading{}, 2048).fit == Fit::Waiting && assess(qwen, MemoryReading{}, 2048).label() == "Waiting for a memory reading");
    MemoryProfile unknown_big = bert;
    unknown_big.tensors.reset();
    unknown_big.weight_bytes = 16.4 * kGiB;
    const FitAssessment bound = assess(unknown_big, gpu, 2048);
    CHECK(bound.fit == Fit::TooLarge && bound.lower_bound);
    CHECK(fit_detail(bound, unknown_big, false) == "The weights alone are 16.4 GiB and 8.2 GiB is free. Context memory for nomic-bert is not estimated yet.");
    const FitAssessment unverified = assess(bert, gpu, 2048);
    CHECK(unverified.fit == Fit::Unverified && unverified.label() == "Fit unverified");
    CHECK(fit_detail(unverified, bert, false) == "The weights are 2.0 GiB. Context memory for nomic-bert is not estimated, so fit is checked when it starts.");
    CHECK(ends_with(fit_detail(unverified, bert, true), "so fit is checked when it starts. Runs from system memory, and turns on the CPU are much slower."));

    // Sizes and labels: they double from 2K up to what the model declares, the declared size is always last, and
    // there is no upper limit (docs/design/models-page.md, "Sizes, best fit and the coding floor").
    CHECK(context_label(2048) == "2K" && context_label(40960) == "40K" && context_label(131072) == "128K" && context_label(128000) == "128K" && context_label(16384) == "16K" &&
          context_label(32000) == "32K" && context_label(512) == "512");
    CHECK(context_label(1048576) == "1M" && context_label(1000000) == "1M" && context_label(2097152) == "2M" && context_label(4194304) == "4M" && context_label(1572864) == "1.5M" &&
          context_label(1500000) == "1.5M" && context_label(200000) == "200K" && context_label(262144) == "256K" && context_label(524288) == "512K");
    CHECK(ladder_steps(qwen) == (std::vector<int>{2048, 4096, 8192, 16384, 32768}));
    MemoryProfile odd = qwen;
    odd.max_context = 40960;
    CHECK(ladder_steps(odd) == (std::vector<int>{2048, 4096, 8192, 16384, 32768, 40960}));
    odd.max_context = 131072;
    CHECK(ladder_steps(odd) == (std::vector<int>{2048, 4096, 8192, 16384, 32768, 65536, 131072}));
    odd.max_context = 128000;
    CHECK(ladder_steps(odd) == (std::vector<int>{2048, 4096, 8192, 16384, 32768, 65536, 128000}) && context_label(ladder_steps(odd).back()) == "128K");
    odd.max_context = 200000;
    CHECK(ladder_steps(odd) == (std::vector<int>{2048, 4096, 8192, 16384, 32768, 65536, 131072, 200000}));
    // A model that holds a million, and one that holds four: every doubling is there and the declared size is last.
    for (int declared : {1048576, 4194304, 1000000}) {
        odd.max_context = declared;
        const std::vector<int> steps = ladder_steps(odd);
        bool doubling = steps.front() == 2048 && steps.back() == declared;
        for (size_t i = 1; i + 1 < steps.size(); i++) doubling = doubling && steps[i] == steps[i - 1] * 2;
        CHECK(doubling && steps[steps.size() - 2] < declared && steps[steps.size() - 2] * 2 >= declared);
        CHECK(steps.size() == (declared == 4194304 ? 12u : 10u) && ladder_steps(static_cast<int64_t>(declared)) == steps);
    }
    CHECK(ladder_steps(llama) == (std::vector<int>{2048, 4096, 8192, 16384, 32768}) && ladder_steps(0) == ladder_steps(llama));  // undeclared: up to 32K
    CHECK(parse_context_size("16384") == 16384 && parse_context_size("16k") == 16384 && parse_context_size("16K") == 16384 && parse_context_size(" 32k ") == 32768);
    CHECK(parse_context_size("48k") == 49152 && parse_context_size("200000") == 200000 && parse_context_size("1m") == 1048576 && parse_context_size("1M") == 1048576 &&
          parse_context_size("1.5m") == 1572864 && parse_context_size("4m") == 4194304);
    CHECK(!parse_context_size("cpu") && !parse_context_size("100") && !parse_context_size("k") && !parse_context_size("-16k") && !parse_context_size("m") && !parse_context_size("1.5") &&
          !parse_context_size("1.m") && !parse_context_size("99999999999"));
    CHECK(group_digits(32768) == "32,768" && group_digits(262144) == "262,144" && group_digits(512) == "512");
    // A model that declares nothing is taken at the size asked for; one that declares is never taken at more.
    CHECK(assess(llama, gpu, 65536).tokens == 65536 && assess(qwen, gpu, 65536).tokens == 32768);

    // The best fit: the largest size that sits wholly in the memory, else the coding floor with the overflow elsewhere.
    const int floor = sizes::coding_floor();
    const sizes::BestFit fits = sizes::best_fit(qwen, gpu, nullptr);
    CHECK(fits.whole && !fits.processor && fits.context == 16384 && fits.why == "largest that fits the graphics card");
    const sizes::BestFit cpu = sizes::best_fit(unknown_big, gpu, nullptr);
    CHECK(!cpu.whole && cpu.context == std::min(floor, unknown_big.context_cap()));
    MemoryProfile tight = qwen;
    tight.weight_bytes = 7.5 * kGiB;
    const sizes::BestFit headroom = sizes::best_fit(tight, gpu, nullptr);
    CHECK(!headroom.whole && headroom.context == std::min(floor, 32768) && headroom.why == "too big for the graphics card, so part goes to system memory");
    const sizes::BestFit unread = sizes::best_fit(qwen, MemoryReading{}, nullptr);
    CHECK(!unread.whole && unread.context == std::min(floor, 32768) && unread.why == "memory is measured when it loads");

    // Readings.
    const auto nvidia = parse_nvidia_memory("NVIDIA GeForce RTX 4070, 8396, 12282\nNVIDIA RTX A2000, 9000, 12000\nnot a card\n");
    CHECK(nvidia && nvidia->device == "NVIDIA RTX A2000" && nvidia->gpu && nvidia->free_bytes == 9000.0 * 1048576 && nvidia->total_bytes == 12000.0 * 1048576);
    CHECK(!parse_nvidia_memory("") && !parse_nvidia_memory("No devices were found\n"));
    const auto system = parse_meminfo("MemTotal:       16384000 kB\nMemFree:  100 kB\nMemAvailable:    8192000 kB\n");
    CHECK(system && !system->gpu && system->device == "System memory" && system->total_bytes == 16384000.0 * 1024 && system->free_bytes == 8192000.0 * 1024);
    CHECK(system && system->label() == "System memory · " + gib_text(8192000.0 * 1024 / kGiB) + " GiB free");
    CHECK(!parse_meminfo("nothing"));

    // List summaries.
    LocalModel coder{"Coder-7B-Q4_K_M", (root / "coder/Coder-7B-Q4_K_M.gguf").string(), 4 * GiB, "Test"};
    const FitSummary summary = sizes::summarize_fit(coder, qwen, gpu);
    std::string marks;
    for (const FitMark& mark : summary.marks) marks += mark.symbol;
    CHECK(marks == "●●●◐" && summary.note == "up to 16K" && summary.marks.back().tone == Tone::Tight);
    const FitSummary none = sizes::summarize_fit(coder, big, gpu);
    CHECK(none.marks.size() == 4 && none.marks[0].symbol == "○" && none.note == "spills at " + context_label(std::min(floor, 32768)));
    CHECK(sizes::summarize_fit(coder, unknown_big, gpu).note == "weights alone exceed free memory");
    CHECK(starts_with(sizes::summarize_fit(coder, bert, gpu).note, "up to "));
    LocalModel embed{"nomic-embed-text", (root / "embed/nomic-embed-text.gguf").string(), 2 * GiB, "Test"};
    CHECK(sizes::summarize_fit(embed, bert, gpu).note == "fits");
    CHECK(quant_in_name("Qwen2.5-Coder-7B-Instruct-Q4_K_M") == "Q4_K_M" && quant_in_name("model-IQ4_XS") == "IQ4_XS" && quant_in_name("plain").empty());
    CHECK(LocalModel{"m", "/x/hub/models--Qwen--Qwen2.5-Coder-7B-Instruct-GGUF/snapshots/abc/m.gguf", 1, "Test"}.repository() == "Qwen/Qwen2.5-Coder-7B-Instruct-GGUF");
    CHECK(coder.repository().empty() && coder.role_label() == "Coding agent");
    CHECK(fit_explanation(qwen).rfind("Model capacity: 32,768 tokens. GGUF file size, FP16 KV cache and bounded prompt batching. Based on", 0) == 0);
}

/// File times move in clock ticks: an edit of the same size in the same tick as a capture keeps size and write time,
/// so a capture must not trust a file written that close to the previous one.
static void test_snapshot_same_tick_edit() {
    Sandbox box;
    box.write("a.txt", "two");
    const Workspace workspace(box.project.string());
    const snapshot::Map first = snapshot::capture(workspace);
    const fs::path file = box.project / "a.txt";
    const fs::file_time_type tick = fs::last_write_time(file);
    box.write("a.txt", "TWO");
    fs::last_write_time(file, tick);
    const snapshot::Map second = snapshot::capture(workspace, first);
    CHECK(second.count("a.txt") && *second.at("a.txt").data == "TWO");
    CHECK(snapshot::changes(first, second).size() == 1);
}

static void test_undo_of_command_changes() {
    Sandbox box;
    box.write("keep.txt", "keep me\n");
    box.write("node_modules/old.js", "x");
    box.write(".git/info/exclude", "node_modules/");
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
    const std::string original = box.read("calc.py");
    const auto approve = [](const ApprovalRequest&) { return true; };
    {
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "printf 'made' > made.txt && printf 'changed' > calc.py && rm keep.txt && printf '\\377\\376\\000x' > image.bin && printf dep > node_modules/dep.js"}}), say("Done.")};
        Agent(store, model, approve, [](const AgentEvent&) {}).run(session, "Run the script");
    }
    std::vector<std::string> paths;
    for (const FileChange& change : session.turns.back().changes) {
        paths.push_back(change.path);
        CHECK(change.by_command);
        if (change.path == "image.bin") CHECK(change.opaque());   // a binary file is kept as a blob
        if (change.path == "keep.txt") CHECK(change.deleted());
        if (change.path == "made.txt") CHECK(change.created() && change.after == "made");
    }
    std::sort(paths.begin(), paths.end());
    CHECK(paths == (std::vector<std::string>{"calc.py", "image.bin", "keep.txt", "made.txt"}));  // dependency folders are not followed
    CHECK(session.messages[session.messages.size() - 2].content.find("Files changed by this command") != std::string::npos);

    // The changes survive a reload, then undo puts everything back.
    Session reloaded = SessionStore(box.home).sessions()[0];
    auto undone = Agent::undo_latest(reloaded, store);
    CHECK(undone && undone->restored.size() == 4 && undone->skipped.empty());
    CHECK(box.read("calc.py") == original && box.read("keep.txt") == "keep me\n");
    CHECK(!fs::exists(box.project / "made.txt") && !fs::exists(box.project / "image.bin"));
    auto redone = Agent::undo_latest(reloaded, store, true);
    CHECK(redone && redone->restored.size() == 4);
    CHECK(box.read("image.bin") == std::string("\xFF\xFE\x00x", 4) && !fs::exists(box.project / "keep.txt"));

    // A file the user changed after the command is left alone.
    box.write("made.txt", "mine now");
    auto again = Agent::undo_latest(reloaded, store);
    CHECK(again && again->skipped == std::vector<std::string>{"made.txt"} && box.read("made.txt") == "mine now");

    // An edit followed by a command on the same file undoes to where the request started.
    Sandbox second;
    SessionStore other(second.home);
    Session mixed = other.create(Workspace(second.project.string()).root(), Permission::WorkspaceEdits);
    ScriptedModel model;
    model.replies = {call("read_file", {{"path", "calc.py"}}), call("write_file", {{"path", "calc.py"}, {"content", "one\n"}}), call("run_shell", {{"command", "printf 'two\\n' >> calc.py"}}), say("Done.")};
    Agent(other, model, approve, [](const AgentEvent&) {}).run(mixed, "Rewrite it");
    CHECK(mixed.turns.back().changes.size() == 1 && mixed.turns.back().changes[0].after == "one\ntwo\n");
    Agent::undo_latest(mixed, other);
    CHECK(second.read("calc.py") == "def add(a, b):\n    return a - b\n");
}

/// A server that answers HTTP 400 to any request that offers tools, as servers without tool support do.
struct ToolRefusingModel : ChatModel {
    std::string id = "refuses-tools-" + new_id();
    std::vector<std::vector<std::string>> seen_tools;
    std::string name() const override { return id; }
    ModelReply complete(const std::vector<ChatMessage>&, const std::vector<ToolSpec>& tools, const std::function<void(const std::string&)>&, const CancelToken&) override {
        seen_tools.emplace_back();
        for (const ToolSpec& tool : tools) seen_tools.back().push_back(tool.name);
        if (!tools.empty()) throw ModelUnavailable("The model server returned HTTP 400. {\"error\":\"tools param requires --jinja flag\"}", 400);
        ModelReply reply;
        reply.text = seen_tools.size() == 2 ? "Hi without tools." : "Again without tools.";
        return reply;
    }
};

/// Automatic compaction off: nothing is summarized, and a full context stops the run with the Windows message.
static void test_automatic_compaction_toggle() {
    Sandbox box;
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root());
    CHECK(session.automatic_compaction);  // on by default
    session.messages = {{"system", "s", {}, ""}, {"user", "one", {}, ""}, {"assistant", "two", {}, ""}, {"user", "three", {}, ""}, {"assistant", "four", {}, ""}};
    session.prompt_tokens = 990;
    session.automatic_compaction = false;
    ScriptedModel model;
    model.window = 1000;
    model.replies = {say("A summary."), say("Done.")};
    Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Go on");
    CHECK(session.state == "Failed" && session.detail == compaction::kFullMessage);
    CHECK(session.compactions == 0 && model.seen.empty());
    CHECK(!SessionStore(box.home).sessions()[0].automatic_compaction);  // the setting is saved
    CHECK(compaction::auto_text("", false).second == "Automatic compaction is off · /compact auto on | off");
    CHECK(compaction::auto_text("on", false).first);
    CHECK_THROWS(compaction::auto_text("sometimes", true));

    // Files saved before the setting existed are on.
    json old = json::parse(read_file(store.folder() / (session.id + ".json")));
    old.erase("automaticCompaction");
    write_file_atomic(store.folder() / (session.id + ".json"), old.dump());
    CHECK(SessionStore(box.home).sessions()[0].automatic_compaction);

    ChatStore chats(box.home);
    ChatConversation conversation = chats.create();
    CHECK(conversation.automatic_compaction);
    conversation.automatic_compaction = false;
    conversation.prompt_tokens = 995;
    ScriptedModel chat_model;
    chat_model.window = 1000;
    chat_model.replies = {say("A summary."), say("Hi.")};
    std::string stopped;
    try {
        chat::send(conversation, "Hello", {}, chat_model, chats, nullptr, nullptr, nullptr);
    } catch (const Error& error) {
        stopped = error.what();
    }
    CHECK(stopped == compaction::kChatFullMessage && chat_model.seen.empty());
}

/// A server that refuses tools gets the message again without them, and is sent none for the rest of the run.
static void test_tool_refusal() {
    Sandbox box;
    ChatStore store(box.home);
    ChatTools tools;
    tools.home = box.home;
    tools.approve = [](const ApprovalRequest&) { return ChatAnswer::No; };
    ChatConversation conversation = store.create();
    ToolRefusingModel model;
    CHECK(chat::calls_tools(model) && !chat::offered(conversation, tools).empty());
    chat::send(conversation, "Hello", {}, model, store, nullptr, nullptr, &tools);
    CHECK(model.seen_tools.size() == 2 && !model.seen_tools[0].empty() && model.seen_tools[1].empty());
    CHECK(conversation.messages.back().content == "Hi without tools.");
    CHECK(!chat::calls_tools(model));
    chat::send(conversation, "Again", {}, model, store, nullptr, nullptr, &tools);
    CHECK(model.seen_tools.size() == 3 && model.seen_tools[2].empty());
    CHECK(chat::refuses_tools(ModelUnavailable("The model server returned HTTP 501.", 501)));
    CHECK(chat::refuses_tools(ModelUnavailable("The model server returned HTTP 422. Unsupported parameter: functions", 422)));
    CHECK(!chat::refuses_tools(ModelUnavailable("The model server returned HTTP 500. tools are not supported", 500)));
    CHECK(!chat::refuses_tools(ModelUnavailable("The model server returned HTTP 400. context length exceeded", 400)));

    // A message the server finds too long comes back with the server's words, and tools stay on.
    struct TooLongModel : ChatModel {
        std::string id = "too-long-" + new_id();
        int calls = 0;
        std::string name() const override { return id; }
        ModelReply complete(const std::vector<ChatMessage>&, const std::vector<ToolSpec>&, const std::function<void(const std::string&)>&, const CancelToken&) override {
            calls++;
            throw ModelUnavailable("The model server returned HTTP 400. {\"error\":\"context length exceeded\"}", 400);
        }
    } too_long;
    ChatConversation other = store.create();
    std::string shown;
    try {
        chat::send(other, "Hello", {}, too_long, store, nullptr, nullptr, &tools);
    } catch (const Error& error) {
        shown = error.what();
    }
    CHECK(shown.find("context length exceeded") != std::string::npos && too_long.calls == 1 && other.messages.empty());
    CHECK(chat::calls_tools(too_long) && !chat::offered(other, tools).empty());
    CHECK(!chat::refuses_tools(Error("tool")));  // not an answer from the server
}

/// The core behind /agent new, /commands new, /reasoning and /theme light|dark|system.
static void test_cli_parity() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    const fs::path agent = customization::create(workspace, "careful", false);
    const fs::path command = customization::create(workspace, "ship", true);
    CHECK(agent == box.project / ".mason/agents/careful.md" && command == box.project / ".mason/commands/ship.md");
    CHECK(read_file(agent).rfind("---\ndescription: \n---\n\n# careful\n", 0) == 0);
    CHECK(customization::agents(box.home, workspace.root()).size() == 1 && customization::commands(box.home, workspace.root())[0].name == "ship");
    CHECK_THROWS(customization::create(workspace, "careful", false));
    CHECK_THROWS(customization::create(workspace, "../out", true));
    CHECK_THROWS(customization::create(workspace, "compact", true));

    SessionStore store(box.home);
    Session session = store.create(workspace.root());
    session.reasoning = "low";
    store.save(session);
    CHECK(SessionStore(box.home).sessions()[0].reasoning == "low");

    CHECK(theme::saved_mode(box.home) == "system");
    theme::save_mode(box.home, "dark");
    CHECK(theme::saved_mode(box.home) == "dark" && read_file(box.home / "appearance") == "dark");
    CHECK_THROWS(theme::save_mode(box.home, "kiln"));
}

static void test_custom_agents_and_commands() {
    Sandbox box;
    box.write(".claude/commands/review.md", "---\ndescription: Review one file\n---\nReview $1 for $2. All: $ARGUMENTS");
    box.write(".claude/commands/tests.md", "Explain the tests.");
    box.write(".claude/commands/undo.md", "not a command");
    box.write(".mason/agents/careful.md", "---\nname: careful\ndescription: Slow and careful\n---\nNever guess.");
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);

    const std::vector<Definition> commands = customization::commands(store.home(), session.workspace);
    CHECK(commands.size() == 2 && commands[0].name == "review" && commands[1].name == "tests");  // reserved names are skipped
    CHECK(commands[0].description == "Review one file" && commands[0].source == ".claude/commands/review.md");
    CHECK(customization::expand(commands, "/review calc.py \"off by one\"") == std::optional<std::string>("Review calc.py for off by one. All: calc.py \"off by one\""));
    CHECK(customization::expand(commands, "/tests quickly") == std::optional<std::string>("Explain the tests.\n\nquickly"));
    CHECK(!customization::expand(commands, "/missing") && !customization::expand(commands, "review calc.py"));
    CHECK(customization::agents(store.home(), session.workspace).size() == 1);

    session.agent = "careful";
    ScriptedModel model;
    model.replies = {say("Reviewed.")};
    Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "/review calc.py bugs");
    const std::string sent = model.seen[0].back().content;
    CHECK(sent.find("Never guess.") != std::string::npos && sent.find("Review calc.py for bugs.") != std::string::npos);
    CHECK(session.turns.back().request == "/review calc.py bugs");  // the session shows what was typed
    CHECK(SessionStore(box.home).sessions()[0].agent == "careful");
}

static void test_compaction() {
    Sandbox box;
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
    session.messages = {{"system", "sys", {}, ""}, {"user", "first", {}, ""}, {"assistant", "", {{"a", "read_file", "{\"path\":\"calc.py\"}"}}, ""},
                        {"tool", "1\tdef add", {}, "a"}, {"assistant", "It subtracts.", {}, ""}, {"user", "second", {}, ""},
                        {"assistant", "", {{"b", "read_file", "{}"}}, ""}, {"tool", "more", {}, "b"}};
    CHECK(compaction::cut(session.messages, 1) == 6);  // a tool result stays with the call that asked for it
    ScriptedModel summariser;
    summariser.replies = {say("The user asked about calc.py; add subtracts.")};
    CHECK(compaction::compact(session, summariser, 1));
    CHECK(session.messages.size() == 4 && session.messages[1].role == "user" && session.messages[2].role == "assistant" && session.messages[3].role == "tool");
    CHECK(session.messages[1].content.find("add subtracts") != std::string::npos && session.archived.size() == 5);
    CHECK(summariser.seen[0][1].content.find("calls read_file") != std::string::npos);

    // A manual compaction keeps nothing; the summary travels with the next request.
    session.messages.push_back({"assistant", "Done.", {}, ""});
    summariser.replies = {say("All of it.")};
    CHECK(compaction::compact(session, summariser, 0));
    CHECK(session.messages.size() == 1 && session.pending_note.find("All of it.") != std::string::npos && session.compactions == 2);
    store.save(session);
    CHECK(SessionStore(box.home).sessions()[0].archived.size() == session.archived.size());

    // A run compacts by itself when the context is nearly full.
    Session busy = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
    ScriptedModel answers;
    for (int number = 1; number <= 4; number++) answers.replies.push_back(say("Answer."));
    for (int number = 1; number <= 4; number++) Agent(store, answers, nullptr, [](const AgentEvent&) {}).run(busy, "question " + std::to_string(number));
    busy.prompt_tokens = 900;
    const int next = compaction::next_prompt(busy.prompt_tokens, busy.messages);
    CHECK(compaction::needed(busy, next, 1000) && !compaction::needed(busy, next, 4000) && !compaction::needed(busy, next, 0));
    ScriptedModel model;
    model.window = 1000;
    model.replies = {say("Earlier: two questions were answered."), say("Five.")};
    Agent(store, model, nullptr, [](const AgentEvent&) {}).run(busy, "fifth question");
    CHECK(busy.state == "Completed" && busy.compactions == 1 && model.seen[1].size() < 10);
    bool continued = false;
    for (const ChatMessage& message : model.seen[1]) continued = continued || message.content.find("two questions were answered") != std::string::npos;
    CHECK(continued && model.seen[1].back().content.find("fifth question") != std::string::npos);
}

/// By its full path, because a server starts in its program's folder.
static std::string mcp_test_server() { return (fs::path(MASON_SHARED_SOURCE).parent_path() / "linux" / "tests" / "mcp-test-server.py").lexically_normal().string(); }

static void test_mcp() {
    Sandbox box;
    fs::create_directories(box.home);
    // The file is read like the one the Windows app writes, whatever the case of its keys.
    std::ofstream(box.home / "mcp-servers.json") << R"([{"Name":"docs","Endpoint":"http://127.0.0.1:8088/mcp","Tools":["search_docs"]},{"name":"off","endpoint":"http://127.0.0.1:9/mcp","tools":[],"enabled":false}])";
    CHECK(mcp::all(box.home).size() == 2);
    const std::vector<McpServer> usable = mcp::enabled(box.home);
    CHECK(usable.size() == 1 && usable[0].name == "docs" && usable[0].allows_tool("search_docs"));
    for (const char* bad : {"http://example.com/mcp", "ftp://127.0.0.1/mcp", "http://127.0.0.1.evil.example/mcp", "http://user@127.0.0.1/mcp", "http://localhost:1/mcp"}) {
        McpServer server;
        server.name = "x";
        server.endpoint = bad;
        CHECK_THROWS(mcp::validate(server));
    }
    McpServer relative;
    relative.name = "x";
    relative.executable = "relative/program";
    CHECK_THROWS(mcp::validate(relative));
    McpServer one, two;
    one.name = two.name = "same";
    one.endpoint = "http://127.0.0.1:1/mcp";
    two.endpoint = "http://127.0.0.1:2/mcp";
    CHECK_THROWS(mcp::save({one, two}, box.home));
    mcp::save({one}, box.home);
    CHECK(read_file(box.home / "mcp-servers.json").find("\"Name\"") != std::string::npos);  // written with the keys Windows uses

    const std::string python = "/usr/bin/python3";
    const std::string script = mcp_test_server();
    if (access(python.c_str(), X_OK) != 0 || !fs::exists(script)) {
        std::cout << "  note: python3 or the MCP test server is missing; the connection checks were skipped.\n";
        return;
    }

    // A server started as a program: listed, called, and held to its allowlist.
    McpServer program;
    program.name = "test";
    program.executable = python;
    program.arguments = {script, "stdio"};
    program.tools = {"echo", "fail"};
    program.resources = {"note://hello"};
    const std::vector<McpTool> offered = mcp::discover(program);
    CHECK(offered.size() == 2 && offered[0].name == "echo" && offered[1].name == "fail");
    CHECK(mcp::request(program, mcp::Operation::Call, "echo", {{"text", "hi"}}).find("echo: hi") != std::string::npos);
    CHECK(mcp::request(program, mcp::Operation::Read, "note://hello").find("hello from the test server") != std::string::npos);
    CHECK(mcp::call(program, "fail", json::object()).failed);
    program.tools = {"fail"};
    CHECK(mcp::request(program, mcp::Operation::Tools).find("\"echo\"") == std::string::npos);  // the agent only sees allowed tools
    CHECK_THROWS(mcp::request(program, mcp::Operation::Call, "echo", {{"text", "hi"}}));
    CHECK_THROWS(mcp::request(program, mcp::Operation::Read, "note://other"));

    // A program that exits without answering is an error straight away, not a wait.
    McpServer silent;
    silent.name = "silent";
    silent.executable = python;
    silent.arguments = {"-c", "pass"};
    const auto started = std::chrono::steady_clock::now();
    CHECK_THROWS(mcp::discover(silent));
    CHECK(std::chrono::steady_clock::now() - started < std::chrono::seconds(10));

    // Over HTTP: the session id from initialize is sent again, and a reply sent as an event stream is read.
    const int port = 18600 + static_cast<int>(getpid() % 300);
    const pid_t child = fork();
    if (child == 0) {
        const int null = open("/dev/null", O_WRONLY);
        dup2(null, STDOUT_FILENO);
        dup2(null, STDERR_FILENO);
        execl(python.c_str(), python.c_str(), script.c_str(), "http", std::to_string(port).c_str(), static_cast<char*>(nullptr));
        _exit(127);
    }
    McpServer web;
    web.name = "web";
    web.endpoint = "http://127.0.0.1:" + std::to_string(port) + "/mcp";
    web.tools = {"echo"};
    std::vector<McpTool> listed;
    for (int attempt = 0; attempt < 40 && listed.empty(); attempt++) {
        try { listed = mcp::discover(web); } catch (const std::exception&) { usleep(150 * 1000); }
    }
    CHECK(listed.size() == 2);
    bool echoed = false;
    try { echoed = mcp::request(web, mcp::Operation::Call, "echo", {{"text", "over http"}}).find("echo: over http") != std::string::npos; } catch (const std::exception& error) { std::cerr << "  " << error.what() << "\n"; }
    CHECK(echoed);
    kill(child, SIGKILL);
    waitpid(child, nullptr, 0);

    // The agent calls an MCP tool only after the user allows it, even in Auto, because the call is not sandboxed.
    program.tools = {"echo"};
    mcp::save({program}, box.home);
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::Auto);
    std::vector<ApprovalRequest> asked;
    ScriptedModel model;
    model.replies = {call("mcp_call", {{"server", "test"}, {"tool", "echo"}, {"arguments_json", "{\"text\":\"from the agent\"}"}}), say("Called it.")};
    Agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request); return true; }, [](const AgentEvent&) {}).run(session, "Use the test server");
    CHECK(asked.size() == 1 && asked[0].subject == "test/echo" && asked[0].detail.find("from the agent") != std::string::npos);
    CHECK(session.activities.back().state == "completed" && session.activities.back().result.find("echo: from the agent") != std::string::npos);
    CHECK(model.seen[0][0].content.find("MCP servers: test") != std::string::npos);

    ScriptedModel declined;
    declined.replies = {call("mcp_call", {{"server", "test"}, {"tool", "echo"}, {"arguments_json", "{}"}}), call("mcp_call", {{"server", "test"}, {"tool", "fail"}, {"arguments_json", "{}"}}), say("Stopped.")};
    Agent(store, declined, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {}).run(session, "Again");
    const size_t count = session.activities.size();
    // A declined call is not made, and a tool outside the allowlist is refused without asking.
    CHECK(session.activities[count - 2].state == "denied" && session.activities[count - 1].state == "failed");
}

static void test_chat() {
    Sandbox box;
    fs::create_directories(box.home);
    ChatStore store(box.home);
    ChatConversation conversation = store.create();
    std::ofstream(box.home / "notes.txt", std::ios::binary) << "line one\n```\nfenced\n```";
    std::ofstream(box.home / "image.bin", std::ios::binary) << std::string("\xFF\xFE\x00\x01", 4);
    std::ofstream(box.home / "large.txt", std::ios::binary) << std::string(ChatAttachment::kMaxBytes + 1, 'x');
    CHECK_THROWS(ChatAttachment::from_file(box.home / "image.bin"));
    CHECK_THROWS(ChatAttachment::from_file(box.home / "large.txt"));
    const ChatAttachment notes = ChatAttachment::from_file(box.home / "notes.txt");

    // A chat is saved, carries attachments and offers no tools.
    ScriptedModel model;
    model.replies = {say("It has a fenced block."), say("Second answer.")};
    std::string streamed;
    chat::send(conversation, "What is in this file?", {notes}, model, store, [&](const std::string& text) { streamed += text; });
    CHECK(streamed == "It has a fenced block." && conversation.title == "What is in this file?");
    CHECK(conversation.messages.size() == 3 && conversation.messages[0].content.find("no tools") != std::string::npos);
    CHECK(conversation.messages[1].content.find("Attached file notes.txt:\n````\nline one") != std::string::npos);  // a longer fence around a file with a fence
    chat::send(conversation, "And again?", {}, model, store, nullptr);
    CHECK(model.seen[1].size() == 4 && model.seen[1].back().role == "user");
    {
        ChatStore reloaded(box.home);
        CHECK(reloaded.conversations().size() == 1 && reloaded.conversations()[0].messages.size() == 5 && reloaded.conversations()[0].model == "scripted");
    }

    // A failed request keeps the question, and the next message joins it.
    ChatConversation second = store.create();
    ScriptedModel empty;
    CHECK_THROWS(chat::send(second, "Hello?", {}, empty, store, nullptr));
    CHECK(second.messages.size() == 2 && second.messages[1].role == "user");
    ScriptedModel answers;
    answers.replies = {say("Yes.")};
    chat::send(second, "Still there?", {}, answers, store, nullptr);
    CHECK(second.messages.size() == 3 && second.messages[1].content.find("Hello?") != std::string::npos && second.messages[1].content.find("Still there?") != std::string::npos);
    CHECK_THROWS(chat::send(second, "   ", {}, answers, store, nullptr));

    // A long chat is shortened for the model before the next answer. Every message stays in it (chat_shortening_tests.inc).
    ChatConversation busy = store.create();
    ScriptedModel four;
    for (int number = 1; number <= 4; number++) four.replies.push_back(say("Answer."));
    for (int number = 1; number <= 4; number++) chat::send(busy, "Question " + std::to_string(number), {}, four, store, nullptr);
    busy.prompt_tokens = 900;
    ScriptedModel full;
    full.window = 1000;
    full.replies = {say("Earlier: four questions were answered."), say("Answer 5.")};
    chat::send(busy, "Question 5", {}, full, store, nullptr);
    bool continued = false;
    for (const ChatMessage& message : full.seen[1]) continued = continued || message.content.find("four questions were answered") != std::string::npos;
    CHECK(busy.compactions == 1 && continued && busy.archived.empty() && busy.messages.size() == 11 && full.seen[1].back().content.find("Question 5") != std::string::npos);

    store.remove(conversation.id);
    CHECK(ChatStore(box.home).conversations().size() == 2);
}

static void test_queue_and_steer() {
    Sandbox box;
    SessionStore store(box.home);
    const auto quiet = [](const AgentEvent&) {};

    // A queued message runs after the request completes.
    {
        Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
        ScriptedModel model;
        model.replies = {say("One."), say("Two.")};
        Agent agent(store, model, nullptr, quiet);
        model.on_request = [&](size_t number) { if (number == 1) agent.send_while_running("second question", false); };
        agent.run(session, "first question");
        CHECK(session.turns.size() == 2 && session.turns[1].request == "second question" && session.turns[1].answer == "Two.");
        CHECK(session.pending_input.empty());
        CHECK_THROWS(agent.send_while_running("too late", false));  // nothing is running any more
    }

    // A queued message waits after a failure, is saved, and /queue resumes it.
    {
        Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
        ScriptedModel failing;
        Agent agent(store, failing, nullptr, quiet);
        failing.on_request = [&](size_t) { agent.send_while_running("do this next", false); };
        agent.run(session, "first question");
        CHECK(session.state == "Failed" && session.pending_input.size() == 1 && session.pending_input[0].text == "do this next");
        bool saved = false;
        const SessionStore reloaded(box.home);
        for (const Session& item : reloaded.sessions()) saved = saved || (item.id == session.id && item.pending_input.size() == 1);
        CHECK(saved);
        ScriptedModel next;
        next.replies = {say("Done next.")};
        Agent(store, next, nullptr, quiet).run(session, "/queue");
        CHECK(session.turns.back().request == "do this next" && session.state == "Completed" && session.pending_input.empty());
        ScriptedModel none;
        Agent(store, none, nullptr, quiet).run(session, "/queue");
        CHECK(session.detail == "No messages are queued.");
    }

    // Steering (docs/design/agent-loop.md §7): the message joins before the next model call, without cancelling the
    // step that is running; it shows under the request it steered.
    {
        Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
        ScriptedModel model;
        model.delay_ms = 300;
        model.replies = {call("read_file", {{"path", "calc.py"}}), say("Steered answer.")};
        Agent agent(store, model, nullptr, quiet);
        model.on_request = [&](size_t number) { if (number == 1) agent.send_while_running("actually, do this instead", true); };
        agent.run(session, "long task");
        CHECK(session.turns.size() == 1 && session.turns[0].answer == "Steered answer." && session.turns[0].steering == std::vector<std::string>{"actually, do this instead"});
        CHECK(session.state == "Completed" && session.activities.size() == 1 && session.activities[0].state == "completed");  // the step in flight finished
        CHECK(model.seen.size() == 2 && model.seen[1].back().role == "user" && model.seen[1].back().content == std::string(Agent::kSteerLead) + "actually, do this instead");
        const std::optional<Session> saved = store.reload(session.id);
        CHECK(saved && saved->turns.back().steering == std::vector<std::string>{"actually, do this instead"});
    }

    // The caller's stop ends the run, and a message queued before it stays queued.
    {
        Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
        ScriptedModel model;
        model.delay_ms = 2000;
        model.replies = {say("Never.")};
        Agent agent(store, model, nullptr, quiet);
        const CancelToken cancel = make_cancel();
        model.on_request = [&](size_t) { agent.send_while_running("later", false); cancel->store(true); };
        agent.run(session, "long task", cancel);
        CHECK(session.state == "Stopped" && session.turns.size() == 1 && session.pending_input.size() == 1);
    }
}

static void test_schedules() {
    setenv("TZ", "UTC", 1);
    tzset();
    Sandbox box;
    box.write("a.py", "x = 1\n");
    const std::string project = Workspace(box.project.string()).root();
    const ModelEndpoint endpoint{"http://127.0.0.1:1/", "scripted", ""};
    auto at = [](const char* text) {
        std::tm parts{};
        strptime(text, "%Y-%m-%dT%H:%M:%SZ", &parts);
        return timegm(&parts);
    };
    auto make = [&](Schedule::Cadence cadence, int hour, int minute, int weekday = 1) {
        Schedule schedule;
        schedule.cadence = cadence;
        schedule.hour = hour;
        schedule.minute = minute;
        schedule.weekday = weekday;
        return schedule;
    };
    // 2026-11-27 is a Friday.
    const std::time_t friday = at("2026-11-27T10:30:00Z");
    CHECK(make(Schedule::Cadence::Hourly, 0, 45).next(friday) == at("2026-11-27T10:45:00Z"));
    CHECK(make(Schedule::Cadence::Hourly, 0, 15).next(friday) == at("2026-11-27T11:15:00Z"));
    CHECK(make(Schedule::Cadence::Daily, 9, 0).next(friday) == at("2026-11-28T09:00:00Z"));
    CHECK(make(Schedule::Cadence::Daily, 18, 0).next(friday) == at("2026-11-27T18:00:00Z"));
    CHECK(make(Schedule::Cadence::Weekdays, 9, 0).next(friday) == at("2026-11-30T09:00:00Z"));  // the weekend is skipped
    CHECK(make(Schedule::Cadence::Weekly, 9, 0, 3).next(friday) == at("2026-12-02T09:00:00Z"));  // the next Wednesday
    CHECK(make(Schedule::Cadence::Weekly, 9, 0, 3).summary() == "Every Wednesday at 09:00" && make(Schedule::Cadence::Hourly, 0, 5).summary() == "Every hour at :05");

    // The /schedule command adds, lists, switches and removes.
    CHECK(starts_with(schedules::command("", box.home, project, endpoint), "No schedules."));
    const std::string added = schedules::command("add tidy weekly wed 09:00 auto -- Run the linter -- and fix what it finds", box.home, project, endpoint, friday);
    CHECK(added.find("every wednesday at 09:00") != std::string::npos && added.find("Auto") != std::string::npos);
    schedules::command("add report hourly :45 -- Read a.py and report", box.home, project, endpoint, friday);
    std::vector<Schedule> saved = schedules::load(box.home);
    CHECK(saved.size() == 2 && saved[0].name == "tidy" && saved[0].prompt == "Run the linter -- and fix what it finds" && saved[0].automatic && !saved[1].automatic);
    CHECK(saved[1].cadence == Schedule::Cadence::Hourly && saved[1].created == friday);
    CHECK(schedules::command("list", box.home, project, endpoint, friday).find("report  ·  Every hour at :45  ·  Plan") != std::string::npos);
    for (const char* bad : {"add tidy daily 09:00 -- again", "add x daily 25:00 -- p", "add x weekly 09:00 -- p", "add x daily 09:00", "add two words daily 09:00 -- p", "remove nothing", "nonsense"}) {
        CHECK_THROWS(schedules::command(bad, box.home, project, endpoint, friday));
    }
    CHECK_THROWS(schedules::command("add x daily 09:00 -- p", box.home, project, std::nullopt));  // a schedule needs a model
    CHECK(schedules::command("off tidy", box.home, project, endpoint) == "tidy is off.");
    CHECK(schedules::command("remove tidy", box.home, project, endpoint) == "Removed tidy.");

    // A due schedule runs once, unattended, and records its outcome.
    CHECK(schedules::due(schedules::load(box.home), at("2026-11-27T10:40:00Z")).empty());
    const std::vector<Schedule> due = schedules::due(schedules::load(box.home), at("2026-11-27T13:50:00Z"));  // three hours with nothing checking
    CHECK(due.size() == 1 && due[0].name == "report");
    SessionStore store(box.home);
    ScriptedModel model;
    model.replies = {call("read_file", {{"path", "a.py"}}), call("write_file", {{"path", "a.py"}, {"content", "x = 2\n"}}), say("a.py sets x to 1.")};
    const std::optional<Session> session = schedules::run(due[0], box.home, store, &model);
    CHECK(session && session->title == "Scheduled: report" && session->state == "Completed");
    CHECK(session && session->activities.size() == 2 && session->activities[1].state == "failed");  // a read-only scheduled run cannot edit
    CHECK(box.read("a.py") == "x = 1\n");
    const Schedule after = schedules::load(box.home)[0];
    CHECK(after.last_outcome == "Completed" && session && after.last_session == session->id && after.last_run > 0);
    CHECK(after.next(after.last_run) > after.last_run);  // the missed hours are not made up

    // A model that is not answering is recorded as skipped, and no session is made.
    CHECK(!schedules::run(after, box.home, store));
    CHECK(starts_with(schedules::load(box.home)[0].last_outcome, "Skipped:"));
}

static ModelReply raw_call(const std::string& name, const std::string& arguments) {
    ModelReply reply;
    reply.tool_calls.push_back({new_id(), name, arguments});
    return reply;
}

static void test_extra_tools() {
    const auto approve = [](const ApprovalRequest&) { return true; };
    const auto quiet = [](const AgentEvent&) {};

    // A question stops the request until the user answers.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
        ScriptedModel model;
        model.replies = {call("ask_user", {{"question", "Which currency should totals use?"}}), say("Using EUR.")};
        Agent(store, model, approve, quiet).run(session, "Add totals");
        CHECK(session.state == "Needs your answer" && session.turns[0].answer == "Which currency should totals use?" && model.seen.size() == 1);
        Agent(store, model, approve, quiet).run(session, "EUR");
        CHECK(session.state == "Completed" && session.turns[1].answer == "Using EUR." && model.seen[1].back().content == "EUR");
        CHECK(!session.ask);
    }

    // ask_user's short answers (docs/design/asks.md §1): 2–4 distinct nonblank answers of at most 80 characters, and a
    // recommended one by its 1-based number; anything else is a response error the model repairs.
    {
        CHECK(std::string(asks::kQuestionDescription).find("Give 2–4 short answers in options") != std::string::npos);
        const OpenAsk plain = asks::question({{"question", " Which currency? "}});
        CHECK(plain.text == "Which currency?" && plain.options.empty() && plain.recommended == 0 && asks::rows(plain).empty());
        const OpenAsk chosen = asks::question({{"question", "Which currency?"}, {"options", {"EUR", " USD ", "GBP"}}, {"recommended", 2}});
        CHECK(chosen.options == (std::vector<std::string>{"EUR", "USD", "GBP"}) && chosen.recommended == 2 && asks::first_highlight(chosen) == 1);
        CHECK(asks::question({{"question", "Which?"}, {"options", {"a", "b"}}, {"recommended", "1"}}).recommended == 1);
        CHECK(asks::question({{"question", "Which?"}, {"options", nullptr}}).options.empty());
        CHECK_THROWS(asks::question({{"question", "Which?"}, {"options", {"only one"}}}));
        CHECK_THROWS(asks::question({{"question", "Which?"}, {"options", {"a", "b", "c", "d", "e"}}}));
        CHECK_THROWS(asks::question({{"question", "Which?"}, {"options", {"a", "  "}}}));
        CHECK_THROWS(asks::question({{"question", "Which?"}, {"options", {"Same", "same"}}}));
        // Never refused for length (agent-loop.md §6): a long answer or question is shortened for display only.
        CHECK(asks::question({{"question", std::string(3000, 'q')}, {"options", {"a", std::string(81, 'x')}}}).options[1].size() == 81);
        CHECK_THROWS(asks::question({{"question", "Which?"}, {"options", {"a", 2}}}));
        CHECK_THROWS(asks::question({{"question", "Which?"}, {"options", "a, b"}}));
        CHECK_THROWS(asks::question({{"question", "Which?"}, {"options", {"a", "b"}}, {"recommended", 3}}));
        CHECK_THROWS(asks::question({{"question", "Which?"}, {"options", {"a", "b"}}, {"recommended", 0}}));
        CHECK_THROWS(asks::question({{"question", "Which?"}, {"recommended", 1}}));
        CHECK_THROWS(asks::question({{"question", "  "}, {"options", {"a", "b"}}}));
        // The panel's title, hint, rows, and what a number or typed text sends.
        CHECK(asks::title(chosen) == "Which currency?" && asks::title(asks::question({{"question", std::string(91, 'q')}})) == "Mason is asking");
        CHECK(asks::hint(chosen) == "1–3 or Enter" && asks::rows(chosen)[1].recommended && !asks::rows(chosen)[0].recommended);
        CHECK(asks::pick(chosen, 3) && asks::pick(chosen, 3)->message == "GBP" && !asks::pick(chosen, 3)->level && !asks::pick(chosen, 4) && !asks::pick(chosen, 0));
        CHECK(asks::reply(chosen, " 1 ").message == "EUR" && asks::reply(chosen, "9").message == "9" && asks::reply(chosen, "Yen, please").message == "Yen, please");
        // The access ask: four fixed answers, Edit files recommended; 1–3 set a level, 4 stays in Plan.
        OpenAsk access = asks::access({{"reason", "Add a button."}});
        CHECK(asks::title(access) == "Let Mason change files?" && asks::hint(access) == "1–4 or Enter · sets the access chip" && asks::first_highlight(access) == 0);
        const std::vector<asks::Row> rows = asks::rows(access);
        CHECK(rows.size() == 4 && rows[0].answer == "Edit files" && rows[0].recommended && rows[0].detail == "still asks before commands" && rows[1].answer == "Ask before changes" &&
              rows[1].detail == "you OK each one" && rows[2].answer == "Auto" && rows[2].detail == "sandboxed to this project" && rows[3].answer == "Stay in Plan" && rows[3].detail == "describe it instead");
        CHECK(asks::pick(access, 2)->level == access_tools::Level::Ask && asks::pick(access, 2)->message == "Access is now Ask before changes. Go ahead.");
        CHECK(asks::pick(access, 3)->level == access_tools::Level::Auto && asks::pick(access, 3)->message == "Access is now Auto. Go ahead.");
        CHECK(!asks::pick(access, 4)->level && asks::pick(access, 4)->message == "Stay in Plan: describe it instead, without changing files.");
        CHECK(!asks::reply(access, "Only the header").level && asks::reply(access, "Only the header").message == "Only the header");
        CHECK_THROWS(asks::access({{"reason", " "}}));
        CHECK(asks::access({{"reason", std::string(301, 'r')}}).text.size() == 301);

        // In a run: bad options fail the call and the model repairs it; the ask waits on the session, saved, until the next message.
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
        ScriptedModel model;
        model.replies = {call("ask_user", {{"question", "Which currency?"}, {"options", {"EUR"}}}),
                         call("ask_user", {{"question", "Which currency?"}, {"options", {"EUR", "USD"}}, {"recommended", 1}}), say("Using EUR.")};
        Agent(store, model, approve, quiet).run(session, "Add totals");
        CHECK(session.activities.size() == 2 && session.activities[0].state == "failed" && session.activities[0].result.find("2–4 short answers") != std::string::npos);
        CHECK(session.state == "Needs your answer" && session.ending && session.ending->code == "question" && session.turns[0].answer == "Which currency?");
        CHECK(session.ask && !session.ask->access() && session.ask->options == (std::vector<std::string>{"EUR", "USD"}) && session.ask->recommended == 1);
        const std::optional<Session> loaded = SessionStore(box.home).reload(session.id);
        CHECK(loaded && loaded->ask && loaded->ask->options.size() == 2 && loaded->ask->recommended == 1 && loaded->ask->text == "Which currency?");
        Agent(store, model, approve, quiet).run(session, asks::reply(*session.ask, "1").message);
        CHECK(session.state == "Completed" && model.seen.back().back().content == "EUR" && !session.ask);
        CHECK(!session_from_json(to_json(session)).ask);
    }

    // The repository map lists what each file defines.
    {
        Sandbox box;
        box.write("src/cart.ts", "export function total(items) {}\nclass Cart {}\nconst TAX = 0.2\n");
        box.write("src/money.rs", "pub struct Money {}\nfn format(value: Money) -> String { String::new() }\n");
        box.write("notes.txt", "just words\n");
        const Workspace workspace(box.project.string());
        const std::string map = repository_map::outline(workspace);
        CHECK(map.find("calc.py  (3 lines): add") != std::string::npos);
        CHECK(map.find("src/cart.ts  (4 lines): total, Cart, TAX") != std::string::npos);
        CHECK(map.find("src/money.rs  (3 lines): Money, format") != std::string::npos);
        CHECK(map.find("notes.txt  (2 lines)") != std::string::npos && map.find("notes.txt  (2 lines):") == std::string::npos);
        CHECK(repository_map::outline(workspace, "src").find("calc.py") == std::string::npos);
    }

    // Line ranges, several edits at once, a delegated question, and Git status outside a repository.
    {
        Sandbox box;
        std::string big;
        for (int line = 1; line <= 500; line++) big += "line " + std::to_string(line) + (line < 500 ? "\n" : "");
        box.write("big.txt", big);
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {
            call("read_lines", {{"path", "big.txt"}, {"start", "250"}, {"count", 3}}),
            raw_call("apply_edits", R"({"path":"calc.py","edits":[{"old_text":"a - b","new_text":"a + b"},{"old_text":"def add","new_text":"def plus"}]})"),
            raw_call("apply_edits", R"({"path":"calc.py","edits":[{"old_text":"plus","new_text":"sum"},{"old_text":"not there","new_text":"x"}]})"),
            raw_call("delegate_readonly", R"({"question":"What does it return?","paths":["calc.py"]})"),
            say(R"({"findings":[{"answer":"It returns a + b.","path":"calc.py","line":2,"quote":"return a + b"}]})"),
            call("git_status", json::object()),
            say("Done."),
        };
        Agent(store, model, approve, quiet).run(session, "Work on it");
        CHECK(session.state == "Completed" && session.activities.size() == 5);
        // read_lines runs as read_file with offset and limit (docs/design/harness-like-codex-claude.md §3).
        CHECK(session.activities[0].tool == "read_file" && starts_with(session.activities[0].result, "250\tline 250\n251\tline 251\n252\tline 252\n") && ends_with(session.activities[0].result, "[lines 250–252 of 500. Read more with read_file offset=253.]"));
        CHECK(session.activities[1].state == "completed" && session.activities[2].state == "failed");
        CHECK(box.read("calc.py") == "def plus(a, b):\n    return a + b\n");  // the second batch changed nothing because one edit did not apply
        CHECK(session.activities[2].result.find("Edit 2") != std::string::npos && session.activities[2].result.find("Nothing was changed") != std::string::npos);
        CHECK(session.activities[3].result == "calc.py:2  “return a + b”\n  It returns a + b.");
        CHECK(model.seen[4].size() == 2 && model.seen[4][1].content.find("2\t    return a + b") != std::string::npos);  // the separate context sees only the files and the question
        CHECK(session.activities[4].result == "This project is not a Git repository.");
        CHECK(session.turns[0].changes.size() == 1);
        Agent::undo_latest(session, store);
        CHECK(box.read("calc.py") == "def add(a, b):\n    return a - b\n");
    }

    // A command with exact arguments, search paging, and a terminal that is answered line by line.
    {
        Sandbox box;
        std::string many;
        for (int i = 1; i <= 150; i++) many += "needle " + std::to_string(i) + "\n";
        box.write("many.txt", many);
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        std::vector<std::string> asked;
        ScriptedModel model;
        model.replies = {call("run_command", {{"program", "printf"}, {"arguments", json::array({"%s|", "a b", "$HOME", "it's", "*"})}, {"directory", "."}}),
                         call("search_files", {{"query", "needle"}}), call("search_next", {{"cursor", "100"}}), say("Done.")};
        Agent agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request.tool); return true; }, quiet);
        agent.run(session, "Try them");
        CHECK(asked == std::vector<std::string>{"run_command"});  // a command with exact arguments asks like any command outside Auto
        CHECK(session.activities.size() == 3);
        if (session.activities.size() == 3) {
            CHECK(session.activities[0].result.find("a b|$HOME|it's|*|") != std::string::npos);  // nothing in an argument is expanded or split
            const std::string first = session.activities[1].result, second = session.activities[2].result;
            CHECK(first.find("many.txt:100: needle 100") != std::string::npos && first.find("needle 101") == std::string::npos && first.find("search_next and cursor \"100\"") != std::string::npos);
            CHECK(second.find("many.txt:101: needle 101") != std::string::npos && second.find("needle 150") != std::string::npos && second.find("search_next") == std::string::npos);
        }

        Jobs jobs;
        const Workspace workspace(box.project.string());
        const std::string id = jobs.start("read a; echo got $a; read b; echo end $b", workspace, false, true);
        jobs.send(id, "one", false);
        std::string seen;
        for (int i = 0; i < 40 && seen.find("got one") == std::string::npos; i++) seen = jobs.observe(id, false, 250);
        CHECK(seen.find("got one") != std::string::npos && seen.find("running") != std::string::npos);  // the program answered the line and waits for the next
        jobs.send(id, "", true);
        seen = jobs.observe(id, false, 5000);
        CHECK(seen.find("exited 0") != std::string::npos && seen.find("end") != std::string::npos);  // closing the input lets the program finish
        bool refused = false;
        try { jobs.send(id, "late", false); } catch (const Error&) { refused = true; }
        CHECK(refused);  // a terminal that has ended takes no more input
        const std::string plain = jobs.start("sleep 30", workspace, false);
        refused = false;
        try { jobs.send(plain, "x", false); } catch (const Error&) { refused = true; }
        CHECK(refused);  // a job started without input takes none
        // A program that closed its input: the line fails as an error and Mason keeps running.
        const std::string closed = jobs.start("exec 0<&-; sleep 30", workspace, false, true);
        std::this_thread::sleep_for(std::chrono::milliseconds(500));
        refused = false;
        try { jobs.send(closed, "anyone", false); } catch (const Error&) { refused = true; }
        CHECK(refused);
        jobs.stop_all();
    }

    // The map ranks a name, and scripts run single operations that print JSON Lines.
    {
        Sandbox box;
        box.write("main.py", "from calc import add\nprint(add(2, 2))\n");
        box.write("test_calc.py", "from calc import add\n\ndef test_add():\n    assert add(1, 2) == 3\n");
        const Workspace workspace(box.project.string());
        const MapResult found = repository_map::query(workspace, "calc.add");
        std::vector<std::string> kinds;
        for (const MapMatch& match : found.matches) kinds.push_back(match.kind);
        CHECK(!found.matches.empty() && found.matches[0].path == "calc.py" && found.matches[0].line == 1);  // the definition comes first
        CHECK(kinds == (std::vector<std::string>{"definition candidate", "import candidate", "import candidate", "reference candidate", "test reference candidate"}));
        CHECK(repository_map::report(found, "calc.add").find("main.py:2  [reference candidate]  print(add(2, 2))") != std::string::npos);

        std::vector<json> events;
        const auto collect = [&](const std::string& line) { events.push_back(json::parse(line)); };
        const std::string root = box.project.string();
        CHECK(script::run({"map", "--workspace", root, "--query", "add"}, collect) == 0);
        CHECK(events.size() == 1 && events[0]["type"] == "map.result" && events[0]["data"]["matches"].size() == 5);
        events.clear();
        CHECK(script::run({"map", "--workspace", root}, collect) == 1);
        CHECK(events.size() == 1 && events[0]["data"]["message"] == "--query is required.");
        events.clear();
        CHECK(script::run({"git-status", "--workspace", root}, collect) == 0);
        CHECK(events.size() == 1 && events[0]["data"]["repository"] == false);

        events.clear();
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "calc.py"}}), call("write_file", {{"path", "calc.py"}, {"content", "x"}}), say("It subtracts.")};
        CHECK(script::run({"exec", "--workspace", root, "--prompt", "What does add do?", "--profile", (box.home / "runs").string()}, collect, &model) == 0);
        std::vector<std::string> types;
        for (const json& event : events) types.push_back(event["type"].get<std::string>());
        CHECK(types == (std::vector<std::string>{"run.started", "tool.result", "tool.result", "run.checks", "run.finished"}));
        if (events.size() == 5) {
            CHECK(events[0]["data"]["mode"] == "ask" && events[1]["data"]["tool"] == "read_file" && events.back()["data"]["answer"] == "It subtracts.");
            CHECK(events[3]["data"]["paths"] == json::array());
            CHECK(events[3]["data"]["approvalsUnavailable"] == 0);
        }
        events.clear();
        model.replies = {say("Done.")};
        CHECK(script::run({"exec", "--fail-on-approval", "--edits", "--reasoning", "off", "--workspace", root, "--prompt", "Check it", "--profile", (box.home / "runs").string()}, collect, &model) == 0);
        const auto& offered = model.seen_tools.back();
        CHECK(std::find(offered.begin(), offered.end(), "run_command") == offered.end());
        CHECK(std::find(offered.begin(), offered.end(), "write_file") != offered.end());
        CHECK(script::run({"exec", "--reasoning", "invalid", "--workspace", root, "--prompt", "x", "--profile", (box.home / "runs").string()}, collect, &model) == 1);
        CHECK(box.read("calc.py") == "def add(a, b):\n    return a - b\n");  // without --auto the run only reads
        events.clear();
        CHECK(script::run({"exec", "--workspace", root, "--prompt", "x", "--profile", (box.project / "journal").string()}, collect, &model) == 1);  // the journal may not be inside the project
    }

    // An experiment starts from the project as it stands, and a hunk comes back.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        const CommandResult made = shell::run("git init -q . && git add . && git -c user.name=t -c user.email=t@t.invalid commit -qm start", workspace, false);
        CHECK(made.exit_code == 0);
        if (made.exit_code == 0) {
            // An uncommitted edit and an untracked file: the experiment starts with both.
            box.write("calc.py", "def add(a, b):\n    return a - b\n\n\ndef twice(a):\n    return a * 2\n");
            box.write("notes.txt", "draft\n");
            const std::string said = experiments::command("new try", workspace, box.home);
            const std::vector<Experiment> mine = experiments::list(workspace, box.home);
            CHECK(mine.size() == 1);
            if (mine.size() == 1) {
                const Experiment experiment = mine[0];
                CHECK(said.find(experiment.path) != std::string::npos && experiment.branch == "mason/try");
                CHECK(read_file(fs::path(experiment.path) / "notes.txt") == "draft\n" && read_file(fs::path(experiment.path) / "calc.py").find("twice") != std::string::npos);
                CHECK(experiments::changed(experiment).empty());  // a new experiment has changed nothing
                const std::string index = shell::run("git status --porcelain", workspace, false).output;
                CHECK(index.find(" M calc.py") != std::string::npos && index.find("?? notes.txt") != std::string::npos);  // the project's own index is untouched

                write_file_atomic(fs::path(experiment.path) / "calc.py", "def add(a, b):\n    return a + b\n\n\ndef twice(a):\n    return a * 2\n");
                CHECK(experiments::changed(experiment) == std::vector<std::string>{"calc.py"});
                const std::vector<ExperimentHunk> hunks = experiments::hunks(experiment, "calc.py");
                CHECK(hunks.size() == 1);
                if (hunks.size() == 1) {
                    experiments::command("apply try calc.py " + hunks[0].id, workspace, box.home);
                    CHECK(box.read("calc.py").rfind("def add(a, b):\n    return a + b\n", 0) == 0);  // the hunk is in the project
                    bool refused = false;
                    try { experiments::apply(experiment, "calc.py", hunks[0].id); } catch (const Error&) { refused = true; }
                    CHECK(refused);  // a hunk that no longer fits is refused
                }
                bool refused = false;
                try { experiments::apply(experiment, "calc.py", "00000000"); } catch (const Error&) { refused = true; }
                CHECK(refused);  // an unknown hunk is refused
                refused = false;
                try { experiments::create_worktree(workspace, (box.project / "inside").string(), "x"); } catch (const Error&) { refused = true; }
                CHECK(refused);  // a worktree inside the project is refused
            }
        }
    }

    // A delivery is one commit of chosen hunks, and leaves the checkout alone.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        std::vector<std::string> lines;
        for (int i = 1; i <= 30; i++) lines.push_back("line " + std::to_string(i));
        box.write("big.txt", join(lines, "\n") + "\n");
        const CommandResult made = shell::run("git init -q . && git symbolic-ref HEAD refs/heads/main && git config user.name t && git config user.email t@t.invalid && git add . && git commit -qm start && git remote add origin git@github.com:someone/shop.git", workspace, false);
        CHECK(made.exit_code == 0);
        if (made.exit_code == 0) {
            lines[1] = "line two";
            lines[27] = "line twenty-eight";
            box.write("big.txt", join(lines, "\n") + "\n");
            const std::string head = trim(shell::run("git rev-parse HEAD", workspace, false).output);
            const DeliveryReview reviewed = delivery::review(workspace, "main");
            CHECK(reviewed.patches.size() == 2);  // two separate hunks
            if (reviewed.patches.size() == 2) {
                const DeliveryDraft draft = delivery::draft(workspace, "main", reviewed.revision, "Spell out two", {reviewed.patches[0].hunk.id}, box.home);
                CHECK(draft.repository == "someone/shop" && draft.branch.rfind("mason/review-", 0) == 0 && draft.url.empty() && draft.paths == std::vector<std::string>{"big.txt"});
                const std::string shown = shell::run("git show " + draft.commit + ":big.txt && git log -1 --format=%s%n%an " + draft.commit, workspace, false).output;
                CHECK(shown.find("line two\n") != std::string::npos && shown.find("line 28\n") != std::string::npos && shown.find("twenty-eight") == std::string::npos);  // only the chosen hunk
                CHECK(shown.find("Spell out two\nt\n") != std::string::npos);  // the commit carries the user's name
                const std::string after = shell::run("git rev-parse HEAD && git status --porcelain", workspace, false).output;
                CHECK(after.rfind(head, 0) == 0 && after.find(" M big.txt") != std::string::npos);  // the branch, the index and the files are as they were
                const auto current = delivery::current(workspace, box.home);
                CHECK(current && current->commit == draft.commit);
                const delivery::Said all = delivery::command("draft main all Both lines", workspace, box.home);
                CHECK(all.text.find("\"Both lines\" onto main") != std::string::npos && all.text.find("someone/shop") != std::string::npos);
                bool refused = false;
                try { delivery::draft(workspace, "main", std::string(40, '0'), "x", {"a"}, box.home); } catch (const Error&) { refused = true; }
                CHECK(refused);  // a base that moved is refused
                refused = false;
                try { delivery::feedback(workspace, draft); } catch (const Error&) { refused = true; }
                CHECK(refused);  // feedback needs a published draft
            }
        }
        CHECK(delivery::repository("https://github.com/Owner/Repo.git") == "Owner/Repo");
        bool refused = false;
        try { delivery::repository("https://example.com/owner/repo.git"); } catch (const Error&) { refused = true; }
        CHECK(refused);
        const DeliveryFeedback feedback = delivery::parse_feedback(
            R"J({"url":"https://github.com/someone/shop/pull/7","headRefOid":"abc","statusCheckRollup":[{"name":"build","conclusion":"FAILURE","detailsUrl":"https://ci/1"},{"name":"lint","conclusion":"SUCCESS"},{"context":"deploy","state":"ERROR"}],"reviews":[{"state":"CHANGES_REQUESTED","body":"Rename it."},{"state":"APPROVED","body":"ok"}]})J",
            R"J([{"path":"big.txt","line":2,"body":"Why two?"}])J");
        CHECK(feedback.observations == (std::vector<std::string>{"CI · build · FAILURE · https://ci/1", "CI · deploy · ERROR · ", "Review · Rename it.", "big.txt:2 · Why two?"}));
        CHECK(feedback.head == "abc");
    }

    // A background task waits for its approval, finishes, and can be cancelled.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        const std::string root = fs::weakly_canonical(box.project).string();
        auto record = [&](const std::string& id) {
            fs::create_directories(box.home / "background-tasks" / id);
            write_file_atomic(box.home / "background-tasks" / id / "request.json", json{{"id", id}, {"workspace", root}, {"prompt", "Fix add"}, {"endpoint", {{"url", "http://127.0.0.1:1"}, {"model", "m"}, {"key", ""}}}, {"auto", false}, {"created", 1}}.dump());
            write_file_atomic(box.home / "background-tasks" / id / "status.json", json{{"state", "Starting"}, {"detail", ""}, {"pid", 0}, {"started", static_cast<long long>(std::time(nullptr))}, {"session", ""}}.dump());
        };
        auto waiting = [&](const std::string& id) {
            TaskStatus state = background::status(id, box.home);
            for (int i = 0; i < 100 && state.state != background::kNeedsOk; i++) {
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
                state = background::status(id, box.home);
            }
            return state;
        };
        // The worker runs here in the test; a real one is the same code in its own process.
        const std::string first = "aaaaaaaa0001";
        record(first);
        ScriptedModel fix;
        fix.replies = {call("read_file", {{"path", "calc.py"}}), call("write_file", {{"path", "calc.py"}, {"content", "def add(a, b):\n    return a + b\n"}}), say("Fixed add.")};
        int code = -1;
        std::thread worker([&] { code = background::work(first, box.home, &fix); });
        const TaskStatus asked = waiting(first);
        CHECK(asked.state == background::kNeedsOk && asked.approval && asked.approval->tool == "write_file");
        bool refused = false;
        try { background::decide(first, "not-this-one", true, box.home); } catch (const Error&) { refused = true; }
        CHECK(refused);  // an answer for another approval is refused
        CHECK(box.read("calc.py") == "def add(a, b):\n    return a - b\n");  // nothing is written while it waits
        const std::string listed = background::command("", workspace, std::nullopt, false, "/bin/sh", box.home);
        CHECK(listed.find(first) != std::string::npos && listed.find("waiting on:") != std::string::npos);
        background::command("allow " + first, workspace, std::nullopt, false, "/bin/sh", box.home);
        worker.join();
        CHECK(code == 0 && background::status(first, box.home).state == background::kDone);
        CHECK(box.read("calc.py") == "def add(a, b):\n    return a + b\n");
        const std::string shown = background::command("show " + first, workspace, std::nullopt, false, "/bin/sh", box.home);
        CHECK(shown.find("Fixed add.") != std::string::npos && shown.find("write_file calc.py") != std::string::npos);

        const std::string second = "aaaaaaaa0002";
        record(second);
        ScriptedModel touch;
        touch.replies = {call("run_shell", {{"command", "touch made"}}), say("Done.")};
        code = -1;
        std::thread other([&] { code = background::work(second, box.home, &touch); });
        waiting(second);
        background::cancel(second, box.home);
        other.join();
        CHECK(code == 2 && background::status(second, box.home).state == background::kStopped);
        CHECK(!fs::exists(box.project / "made"));  // a cancelled task's pending command never ran
        refused = false;
        try { background::status("../../etc", box.home); } catch (const Error&) { refused = true; }
        CHECK(refused);  // an id is never a path
    }

    // The Website tab's pieces, and the tools that show things to the user.
    {
        Sandbox box;
        box.write("index.html", "<!doctype html><title>Shop</title><h1>Shop</h1><button id=\"add\">Add</button>");
        const Workspace workspace(box.project.string());
        {
            const browser::PageServer pages(workspace);
            CHECK(preview::listening(pages.port()));  // the project's pages are served on this computer
            CHECK(pages.address_of("sub dir/index.html") == "http://127.0.0.1:" + std::to_string(pages.port()) + "/sub%20dir/index.html");
        }
        const auto pick = preview::pick(R"J({"selector":"#add","kind":"button","label":"Add","html":"<button id=\"add\">Add</button>","console":["error: boom (app.js:3)"]})J", "index.html");
        CHECK(pick && pick->selector == "#add");
        if (pick) {
            const std::string note = preview::evidence(*pick);
            CHECK(note.find("selector: `#add`") != std::string::npos && note.find("label: “Add”") != std::string::npos && note.find("error: boom (app.js:3)") != std::string::npos);
        }
        CHECK(!preview::pick(R"({"kind":"button"})", "index.html"));  // a message without a selector is not a pick
        const std::string script = preview::kScript;
        CHECK(script.find("messageHandlers.mason.postMessage") != std::string::npos && script.rfind("(function () {", 0) == 0);

        box.write("mason.workflows.json", R"J({"version": 1, "workflows": {"dev": {"executable": "sh", "arguments": ["-c", "echo starting; exit 3"]}}})J");
        std::string problem;
        try { preview::DevServer server(workspace, "dev", 18473); } catch (const Error& error) { problem = error.what(); }
        CHECK(problem.find("ended before anything listened") != std::string::npos);  // a workflow that ends is not a server
        problem.clear();
        try { preview::DevServer server(workspace, "none", 18473); } catch (const Error& error) { problem = error.what(); }
        CHECK(!problem.empty());  // an unknown workflow is refused

        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
        std::vector<std::string> shown;
        ScriptedModel model;
        model.replies = {call("open_file", {{"path", "calc.py"}, {"line", 2}}), call("open_preview", {{"path", "index.html"}}), call("open_preview", {{"path", "calc.py"}}), say("Look there.")};
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, quiet);
        agent.set_presenter([&](const std::string& kind, const std::string& path, int line) { shown.push_back(kind + " " + path + " " + std::to_string(line)); });
        agent.run(session, "Show me");
        CHECK(shown == (std::vector<std::string>{"file calc.py 2", "page index.html 1"}));  // a file and a page are shown; a page must be HTML
        bool offered = false;
        for (const ToolSpec& tool : Agent::extra_tools(session, workspace)) offered = offered || tool.name == "open_file";
        CHECK(!offered);  // without an app that can show things, the tools are not offered
    }

    // The network relay tunnels only what the user allowed.
    {
        Sandbox box;
        CHECK(network_policy::host("Registry.NPMJS.org", 443) == "registry.npmjs.org");
        for (const auto& [host, port] : std::vector<std::pair<std::string, int>>{{"registry.npmjs.org", 80}, {"localhost", 443}, {"printer.local", 443}, {"10.0.0.5", 443}, {"intranet", 443}, {"a..b.com", 443}, {"-bad.example.com", 443}, {"db.internal", 443}}) {
            bool refused = false;
            try { network_policy::host(host, port); } catch (const Error&) { refused = true; }
            CHECK(refused);
        }
        CHECK(network_policy::is_public({8, 8, 8, 8}) && network_policy::is_public({93, 184, 216, 34}) && network_policy::is_public({0x26, 0x06, 0x47, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1}));
        for (const std::vector<uint8_t>& address : std::vector<std::vector<uint8_t>>{{127, 0, 0, 1}, {10, 1, 2, 3}, {192, 168, 1, 1}, {172, 20, 0, 1}, {169, 254, 169, 254}, {100, 64, 0, 1}, {224, 0, 0, 1}, {0, 0, 0, 0},
                                                                                     {0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xff, 0xff, 127, 0, 0, 1}, {0xfe, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1},
                                                                                     {0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1}, {0x20, 0x01, 0x0d, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1}}) {
            CHECK(!network_policy::is_public(address));  // not on the public internet
        }
        // With nothing set, commands in Auto and the web tools both ask (since 2.19); web only keeps commands offline;
        // off (saved as such) is neither.
        CHECK(network_settings::mode(box.home) == "ask" && network_settings::asks(box.home) && network_settings::web(box.home));
        CHECK(network_settings::command("", box.home).find("On this computer, new sessions start with: Commands in Auto and web_fetch/web_search ask before each new host.") != std::string::npos);
        CHECK(network_settings::command("off", box.home).find("No internet: commands in Auto are offline") != std::string::npos && !network_settings::asks(box.home) && !network_settings::web(box.home));
        CHECK(network_settings::mode(box.home) == "off");
        CHECK(network_settings::command("web", box.home).find("Web only: commands in Auto are offline; web_fetch/web_search ask before each new host.") != std::string::npos &&
              !network_settings::asks(box.home) && network_settings::web(box.home) && network_settings::mode(box.home) == "web");
        CHECK(read_file(box.home / "network.json").find("\"web\"") != std::string::npos);  // web only is saved as such
        CHECK(network_settings::command("ask", box.home).find("ask before each new host") != std::string::npos && network_settings::asks(box.home) && !fs::exists(box.home / "network.json"));
        network_settings::command("off", box.home);
        network_settings::command("default", box.home);
        CHECK(network_settings::mode(box.home) == "ask" && network_settings::asks(box.home) && network_settings::web(box.home));  // default is back to ask
        CHECK(network_settings::command("everything", box.home).find("/network computer web") != std::string::npos);

        // A stand-in for a site: the project's page server on this computer. The test's resolver points names at it.
        box.write("index.html", "<h1>upstream</h1>");
        const Workspace workspace(box.project.string());
        const browser::PageServer site(workspace);
        std::vector<std::string> asked;
        std::mutex lock;
        NetworkRelay relay([&](const std::string& host, const CancelToken&) { std::lock_guard<std::mutex> guard(lock); asked.push_back(host); return host != "denied.example.com"; },
                           [&](const std::string&) { return std::vector<RelayAddress>{{{127, 0, 0, 1}, site.port()}}; }, false);
        // A command outside any sandbox speaks to the relay's socket the way the forwarder does.
        auto exchange = [&](NetworkRelay& through, const std::string& request) {
            box.write("request.txt", request);
            const std::string script = "import socket,sys\ns=socket.socket(socket.AF_UNIX)\ns.settimeout(5)\ns.connect(sys.argv[1])\ns.sendall(open('request.txt','rb').read())\nd=b''\ntry:\n  while True:\n    c=s.recv(4096)\n    if not c: break\n    d+=c\n    if b'</h1>' in d: break\nexcept Exception: pass\nsys.stdout.write(d.decode('latin-1'))\n";
            box.write("exchange.py", script);
            return shell::run("python3 exchange.py " + shell::quote(through.socket_path().string()), workspace, false, 30).output;
        };
        const bool python = shell::run("command -v python3", workspace, false, 10).exit_code == 0;
        if (python) {
            const std::string through = exchange(relay, "CONNECT files.example.com:443 HTTP/1.1\r\nHost: files.example.com:443\r\n\r\nGET /index.html HTTP/1.1\r\nHost: files.example.com\r\nConnection: close\r\n\r\n");
            CHECK(through.rfind("HTTP/1.1 200 Connection established", 0) == 0 && through.find("<h1>upstream</h1>") != std::string::npos);  // an allowed host is tunnelled
            exchange(relay, "CONNECT files.example.com:443 HTTP/1.1\r\n\r\nGET /index.html HTTP/1.1\r\nConnection: close\r\n\r\n");
            CHECK(exchange(relay, "CONNECT denied.example.com:443 HTTP/1.1\r\n\r\n").rfind("HTTP/1.1 403", 0) == 0);  // a host the user refused is not reached
            CHECK(exchange(relay, "CONNECT localhost:443 HTTP/1.1\r\n\r\n").rfind("HTTP/1.1 403", 0) == 0);  // this computer is never a destination
            // sandbox.md §7: approvals are per host and port, HTTP and HTTPS.
            CHECK(exchange(relay, "CONNECT files.example.com:22 HTTP/1.1\r\n\r\n").rfind("HTTP/1.1 200", 0) == 0);  // another port is its own question
            const std::string plain = exchange(relay, "GET http://files.example.com/index.html HTTP/1.1\r\nHost: files.example.com\r\nProxy-Connection: keep-alive\r\n\r\n");
            CHECK(plain.rfind("HTTP/1.1 200", 0) == 0 && plain.find("<h1>upstream</h1>") != std::string::npos);  // plain HTTP is carried
            CHECK(exchange(relay, "GET /index.html HTTP/1.1\r\n\r\n").rfind("HTTP/1.1 405", 0) == 0);  // but only as a proxy request
            CHECK(asked == (std::vector<std::string>{"files.example.com", "denied.example.com", "files.example.com:22", "files.example.com:80"}));  // each destination is asked about once, and a refused one never
            const std::vector<std::string> receipts = relay.receipts();
            CHECK(std::any_of(receipts.begin(), receipts.end(), [](const std::string& line) { return line.rfind("allowed: files.example.com", 0) == 0; }) &&
                  std::find(receipts.begin(), receipts.end(), "denied by you: denied.example.com") != receipts.end());
            // The same relay with its real rule refuses a name that resolves to this computer.
            NetworkRelay strict([](const std::string&, const CancelToken&) { return true; }, [&](const std::string&) { return std::vector<RelayAddress>{{{127, 0, 0, 1}, site.port()}}; });
            CHECK(exchange(strict, "CONNECT rebind.example.com:443 HTTP/1.1\r\n\r\n").rfind("HTTP/1.1 502", 0) == 0);

            // From inside the sandbox, the relay is the one thing a command can reach.
            if (shell::sandbox_available()) {
                box.write("inside.py", "import socket\ns=socket.create_connection(('127.0.0.1', 3128), timeout=5)\ns.sendall(b'CONNECT files.example.com:443 HTTP/1.1\\r\\n\\r\\nGET /index.html HTTP/1.1\\r\\nConnection: close\\r\\n\\r\\n')\nd=b''\ntry:\n  while b'</h1>' not in d:\n    c=s.recv(4096)\n    if not c: break\n    d+=c\nexcept Exception: pass\nprint(d.decode('latin-1'))\ntry:\n  socket.create_connection(('1.1.1.1', 443), timeout=3)\n  print('DIRECT REACHED')\nexcept Exception as e:\n  print('direct refused')\n");
                const CommandResult inside = shell::run("python3 inside.py; echo proxy=$HTTPS_PROXY http=$HTTP_PROXY", workspace, true, 60, nullptr, nullptr, -1, &relay);
                CHECK(inside.output.find("<h1>upstream</h1>") != std::string::npos);  // through the relay
                CHECK(inside.output.find("direct refused") != std::string::npos && inside.output.find("DIRECT REACHED") == std::string::npos);  // and nothing else
                CHECK(inside.output.find("proxy=http://127.0.0.1:3128 http=http://127.0.0.1:3128") != std::string::npos);  // every program gets the proxy
                const CommandResult offline = shell::run("python3 inside.py", workspace, true, 60);
                CHECK(offline.output.find("<h1>upstream</h1>") == std::string::npos);  // without the relay the sandbox has no network at all
                // Real clients find the relay from the proxy settings alone: Python's urllib, pip and npm, where they
                // are installed. None of them may time out or be refused on the way to it.
                const CommandResult fetched = shell::run("python3 -c \"import urllib.request;print(urllib.request.urlopen('http://files.example.com/index.html', timeout=20).read().decode())\"", workspace, true, 60, nullptr, nullptr, -1, &relay);
                CHECK(fetched.exit_code == 0 && fetched.output.find("<h1>upstream</h1>") != std::string::npos);
                auto reached = [](const CommandResult& result) {
                    for (const char* sign : {"ProxyError", "ETIMEDOUT", "ECONNREFUSED", "timed out", "Connection refused", "ECONNRESET"}) {
                        if (result.output.find(sign) != std::string::npos) return false;
                    }
                    return true;
                };
                if (shell::run("python3 -m pip --version", workspace, false, 30).exit_code == 0) {
                    const CommandResult pip = shell::run("python3 -m pip download --no-deps --no-cache-dir --retries 0 --timeout 20 -d /tmp/dl --index-url http://files.example.com/simple/ mason-relay-probe", workspace, true, 90, nullptr, nullptr, -1, &relay);
                    CHECK(reached(pip) && pip.output.find("mason-relay-probe") != std::string::npos);
                    if (!reached(pip)) std::cerr << "  pip through the relay: " << pip.output << "\n";
                }
                if (shell::run("command -v npm", workspace, false, 10).exit_code == 0) {
                    const CommandResult npm = shell::run("npm_config_cache=/tmp/npm-cache npm view mason-relay-probe --registry http://files.example.com/ --fetch-retries 0 --fetch-timeout 20000", workspace, true, 90, nullptr, nullptr, -1, &relay);
                    CHECK(reached(npm) && npm.output.find("404") != std::string::npos);
                    if (!reached(npm) || npm.output.find("404") == std::string::npos) std::cerr << "  npm through the relay: " << npm.output << "\n";
                }
            }
        }
    }

    // A policy switches tools off, and hooks gate the work.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        box.write("mason.workflows.json", R"J({"version": 1, "workflows": {"lint": {"executable": "sh", "arguments": ["-c", "! grep -q TODO calc.py"], "events": ["afterEdit"]}, "gate": {"executable": "sh", "arguments": ["-c", "grep -q 'a + b' calc.py"], "beforeVerify": true}, "deploy": {"executable": "sh", "arguments": ["-c", "touch deployed"]}}})J");
        CHECK(workflows::load(workspace)["gate"].events == std::vector<std::string>{"beforeVerify"});
        trust::accept(workspace.root(), box.home);
        CHECK(policies::command("", workspace, box.home).find("no policy") != std::string::npos);
        policies::command("disable run_shell start_job", workspace, box.home);
        policies::command("workflows lint gate", workspace, box.home);
        const std::string described = policies::command("hooks on", workspace, box.home);
        CHECK(described.find("tools off   run_command, start_job") != std::string::npos && described.find("workflows   gate, lint") != std::string::npos && described.find("hooks       on") != std::string::npos);
        {
            SessionStore store(box.home);
            Session session = store.create(workspace.root(), Permission::Auto);
            ScriptedModel model;
            model.replies = {call("run_shell", {{"command", "touch made"}}), call("run_workflow", {{"name", "deploy"}}), call("read_file", {{"path", "calc.py"}}), call("write_file", {{"path", "calc.py"}, {"content", "# TODO\ndef add(a, b):\n    return a - b\n"}}), say("Done."),
                             call("write_file", {{"path", "calc.py"}, {"content", "def add(a, b):\n    return a + b\n"}}), say("Fixed.")};
            Agent agent(store, model, [](const ApprovalRequest&) { return true; }, quiet);
            agent.set_hooks_need_sandbox(false);
            agent.run(session, "Fix add");
            CHECK(session.activities.size() >= 2 && session.activities[0].result.find("does not allow run_command") != std::string::npos && session.activities[1].result.find("does not allow the workflow deploy") != std::string::npos);
            CHECK(!fs::exists(box.project / "made") && !fs::exists(box.project / "deployed"));
            bool after_edit = false, gate = false;
            for (const ChatMessage& message : session.messages) {
                after_edit = after_edit || (message.role == "tool" && message.content.find("The hook lint (afterEdit) failed") != std::string::npos);
                gate = gate || (message.role == "user" && message.content.find("The hook gate (beforeVerify) failed") != std::string::npos);
            }
            CHECK(session.verification == "Project verification passed");
            CHECK(after_edit);  // an afterEdit hook's failure is on the edit's result
            CHECK(gate);        // a failed gate goes back to the model
            CHECK(session.state == "Completed" && session.turns.back().answer == "Fixed.");
        }
        {
            // A gate that keeps failing hands back once; the next answer is accepted (agent-loop.md §1–2).
            SessionStore store(box.home);
            Session stuck = store.create(workspace.root(), Permission::Auto);
            ScriptedModel model;
            model.replies = {call("read_file", {{"path", "calc.py"}}), call("write_file", {{"path", "calc.py"}, {"content", "def add(a, b):\n    return a - b\n"}}), say("Done."), say("Done."), say("Done."), say("Done.")};
            Agent agent(store, model, [](const ApprovalRequest&) { return true; }, quiet);
            agent.set_hooks_need_sandbox(false);
            stuck.commit_after_run = true;
            agent.run(stuck, "Fix add");
            CHECK(stuck.verification == "Project verification failed");
            const auto handed = std::count_if(stuck.messages.begin(), stuck.messages.end(), [](const ChatMessage& m) { return m.role == "user" && m.content.find("The hook gate (beforeVerify) failed") != std::string::npos; });
            CHECK(stuck.state == "Completed" && handed == 1 && model.replies.size() == 2);
        }
        policies::command("clear", workspace, box.home);
        CHECK(!policies::load(box.home, workspace.root()));
        ProjectPolicy lapsed{"old", fs::weakly_canonical(box.project).string(), {"read_file"}, std::nullopt, std::time(nullptr) - 60, false};
        policies::set(lapsed, box.home, workspace.root());
        CHECK(!policies::load(box.home, workspace.root()));  // a lapsed policy is not in force
        lapsed.expires = 0;
        policies::set(lapsed, box.home, workspace.root());
        bool refused = false;
        try { policies::load(box.home, workspace.root())->check("read_file"); } catch (const Error&) { refused = true; }
        CHECK(refused);
    }

    // Scripts can review a file and serve a project.
    {
        Sandbox box;
        const std::string root = box.project.string();
        std::vector<json> events;
        const auto collect = [&](const std::string& line) { events.push_back(json::parse(line)); };
        ScriptedModel finding;
        finding.replies = {say(R"J([{"path": "calc.py", "line": 2, "evidence": "return a - b", "problem": "It subtracts."}, {"path": "calc.py", "line": 1, "evidence": "not on that line", "problem": "Made up."}])J")};
        CHECK(script::run({"review", "--workspace", root, "--prompt", "add returns the sum", "--path", "calc.py"}, collect, &finding) == 2);  // a finding is exit 2
        CHECK(events.size() == 1 && events[0]["data"]["findings"].size() == 1 && events[0]["data"]["findings"][0]["line"] == 2 && events[0]["data"]["dropped"] == 1);
        events.clear();
        ScriptedModel nothing;
        nothing.replies = {say("[]")};
        CHECK(script::run({"review", "--workspace", root, "--prompt", "x", "--path", "calc.py"}, collect, &nothing) == 0);
        box.write("mason.workflows.json", R"J({"version": 1, "workflows": {"dev": {"executable": "sh", "arguments": ["-c", "exit 3"]}, "site": {"executable": "python3", "arguments": ["-m", "http.server", "18475", "--bind", "127.0.0.1"]}}})J");
        events.clear();
        CHECK(script::run({"serve", "--workspace", root, "--workflow", "dev", "--port", "18474"}, collect) == 1);
        CHECK(events.size() == 1 && events[0]["data"]["message"].get<std::string>().find("ended before anything listened") != std::string::npos);
        if (shell::run("command -v python3", Workspace(root), false, 10).exit_code == 0) {
            box.write("index.html", "<!doctype html><title>Served Shop</title><h1>Shop</h1>");
            events.clear();
            CHECK(script::run({"serve", "--workspace", root, "--workflow", "site", "--port", "18475", "--page", "index.html"}, collect) == 0);
            CHECK(events.size() == 3 && events[0]["type"] == "server.ready" && events[1]["data"]["title"] == "Served Shop");
            CHECK(!preview::listening(18475));  // the server is stopped afterwards
        }
    }

    // A bundle brings skills and documentation to every project.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        const fs::path source = box.base / "shop-kit", data = box.base / "data";
        auto put = [](const fs::path& file, const std::string& text) {
            fs::create_directories(file.parent_path());
            write_file_atomic(file, text);
        };
        put(source / "bundle.json", R"({"name": "shop-kit", "version": "1.2.0", "description": "How the shop team works"})");
        put(source / "skills/release/SKILL.md", "---\ndescription: How to release the shop\n---\nRun the release checklist.\n");
        put(source / "docs/payments.md", "# Payments\nCards are charged at dispatch.\n\n## Refunds\nA refund is allowed within 30 days of delivery.\n\n## Fraud\nOrders over 500 are held.\n");
        put(source / "run.sh", "echo not copied\n");
        put(source / "mcp.json", R"([{"Name": "shop-docs", "Endpoint": "http://127.0.0.1:8088/mcp", "Tools": ["search_docs"]}])");
        CHECK(bundles::command("", data).find("No bundles") != std::string::npos);
        const std::string installed = bundles::command("install " + source.string(), data);
        CHECK(installed.find("Installed shop-kit 1.2.0: 2 files") != std::string::npos && installed.find("names 1 MCP server (shop-docs)") != std::string::npos);
        CHECK(mcp::enabled(data).empty());  // installing a bundle puts no server into use
        CHECK(bundles::command("servers shop-kit", data).find("shop-docs  ·  http://127.0.0.1:8088/mcp  ·  tools: search_docs") != std::string::npos);
        CHECK(bundles::command("servers shop-kit add", data).find("Added, switched off: shop-docs") != std::string::npos);
        CHECK(mcp::all(data).size() == 1 && mcp::all(data)[0].name == "shop-docs" && mcp::enabled(data).empty());  // an added server waits to be switched on
        CHECK(bundles::command("servers shop-kit add", data).find("already in your list") != std::string::npos);
        CHECK(bundles::list(data).size() == 1 && bundles::list(data)[0].name == "shop-kit");
        CHECK(!fs::exists(data / "bundles/shop-kit/run.sh"));  // only skills and docs are copied
        const std::vector<Definition> known = skills::list(workspace, data);
        CHECK(known.size() == 1 && known[0].name == "release");
        Session session;
        session.workspace = workspace.root();
        auto offers = [&](const fs::path& home) {
            for (const ToolSpec& tool : Agent::extra_tools(session, workspace, false, home)) {
                if (tool.name == "read_documentation") return true;
            }
            return false;
        };
        CHECK(offers(data) && !offers(box.base / "empty"));  // with nothing to read, the tool is not offered
        const std::string found = bundles::read("when is a refund allowed", data, workspace);
        CHECK(found.rfind("[shop-kit 1.2.0/docs/payments.md:4]\n## Refunds\nA refund is allowed within 30 days", 0) == 0);
        put(box.project / ".mason/docs/notes.md", "# Local notes\nRefunds over 100 need a manager.\n");
        CHECK(bundles::read("refund manager", data, workspace).rfind("[.mason/docs/notes.md:1]", 0) == 0);  // the project's own docs are read too
        CHECK(bundles::read("kubernetes", data, workspace).find("does not mention") != std::string::npos);
        // A file that is really a link to somewhere else is not taken.
        fs::create_symlink("/etc/hosts", source / "docs/secrets.md");
        bool refused = false;
        try { bundles::install(source.string(), data); } catch (const Error&) { refused = true; }
        CHECK(refused);
        refused = false;
        try { bundles::install(box.project.string(), data); } catch (const Error&) { refused = true; }
        CHECK(refused);  // a folder without bundle.json is not a bundle
        bundles::command("remove shop-kit", data);
        CHECK(bundles::list(data).empty());
    }

    // A model carries out a task on a page, one step at a time.
    if (!browser::find().empty()) {
        Sandbox box;
        box.write("index.html", "<!doctype html><title>Shop</title><h1>Corner Shop</h1><p id=\"status\">Nothing in the cart.</p><input id=\"name\" placeholder=\"Name\"><button id=\"add\" onclick=\"document.getElementById('status').textContent = '1 tea in the cart for ' + document.getElementById('name').value + '.'\">Add tea</button>");
        const Workspace workspace(box.project.string());
        ScriptedModel model;
        model.replies = {say(R"J({"action": "click", "selector": "#missing"})J"), say(R"J({"action": "fill", "selector": "#name", "value": "Ada"})J"),
                         say("I will press it now: {\"action\": \"click\", \"selector\": \"#add\"}"), say(R"J({"action": "done", "answer": "The cart shows 1 tea for Ada."})J")};
        const BrowseOutcome outcome = browse::run(workspace, "index.html", "Add a tea for Ada and say what the cart shows.", model);
        CHECK(outcome.completed && outcome.answer == "The cart shows 1 tea for Ada.");
        CHECK(outcome.steps.size() == 2);  // the step that did not work was taken back
        CHECK(model.seen.size() == 4);
        if (model.seen.size() == 4) {
            CHECK(model.seen[0].back().content.find("Nothing in the cart.") != std::string::npos && model.seen[0].back().content.find("#add") != std::string::npos);  // the model is shown the page and its controls
            CHECK(model.seen[1].back().content.find("did not work") != std::string::npos);  // a failed step is reported back
            CHECK(model.seen[3].back().content.find("1 tea in the cart for Ada.") != std::string::npos);  // the model sees what its steps really led to
        }
        // An independent check reads the page afresh, with a picture, and an answer it does not support is not counted as done.
        ScriptedModel claims, judge;
        claims.replies = {say(R"J({"action": "done", "answer": "The cart holds three teas."})J")};
        judge.replies = {say(R"J({"supported": false, "reason": "The page says nothing is in the cart."})J")};
        const BrowseOutcome checked = browse::run(workspace, "index.html", "Say what is in the cart.", claims, 12, nullptr, &judge, true);
        CHECK(!checked.completed && checked.reviewed && !checked.supported && checked.review == "The page says nothing is in the cart.");
        CHECK(judge.seen.size() == 1 && judge.seen[0].back().content.find("Nothing in the cart.") != std::string::npos);  // the checker is shown the page as it is
        CHECK(judge.seen.size() == 1 && judge.seen[0].back().images.size() == 1 && judge.seen[0].back().images[0].rfind("data:image/png;base64,iVBOR", 0) == 0);  // and a picture of it
        std::vector<json> events;
        ScriptedModel refusing;
        refusing.replies = {say(R"J({"action": "fail", "answer": "There is no checkout on this page."})J")};
        CHECK(script::run({"browse", "--workspace", box.project.string(), "--prompt", "Is there a checkout?"}, [&](const std::string& line) { events.push_back(json::parse(line)); }, &refusing) == 2);
        CHECK(events.size() == 1 && events[0]["data"]["answer"] == "There is no checkout on this page.");
    }

    // Chat attaches pictures and the text of documents.
    {
        Sandbox box;
        const std::string png("\x89PNG\r\n\x1a\n\0\0\0\0", 12);
        write_file_atomic(box.project / "shot.png", png);
        const ChatAttachment picture = ChatAttachment::from_file(box.project / "shot.png");
        CHECK(picture.image == "data:image/png;base64,iVBORw0KGgoAAAAA");
        CHECK(ChatAttachment::word_text(R"(<w:document><w:body><w:p><w:r><w:t>Terms &amp; conditions</w:t></w:r></w:p><w:p><w:r><w:t xml:space="preserve">Net </w:t><w:tab/><w:t>30 days</w:t></w:r></w:p></w:body></w:document>)") == "Terms & conditions\nNet \t30 days\n");
        write_file_atomic(box.project / "blob.bin", std::string("\0\1\2\3", 4));
        bool refused = false;
        try { ChatAttachment::from_file(box.project / "blob.bin"); } catch (const Error&) { refused = true; }
        CHECK(refused);  // a file that is neither text, a picture nor a document is refused
        ChatStore chats(box.home);
        ChatConversation conversation = chats.create();
        ScriptedModel model;
        model.replies = {say("A screenshot.")};
        chat::send(conversation, "What is this?", {picture, ChatAttachment{"notes.txt", "hello", ""}}, model, chats, [](const std::string&) {}, nullptr);
        const ChatMessage* sent = nullptr;
        for (const ChatMessage& message : conversation.messages) {
            if (message.role == "user") sent = &message;
        }
        CHECK(sent && sent->images.size() == 1 && sent->content.find("Attached picture: shot.png") != std::string::npos && sent->content.find("Attached file notes.txt") != std::string::npos);
        CHECK(!model.seen.empty() && model.seen[0].back().images.size() == 1);  // the picture goes to the model with the message
        ChatStore again(box.home);
        bool kept = false;
        for (const ChatConversation& saved : again.conversations()) {
            for (const ChatMessage& message : saved.messages) kept = kept || message.images.size() == 1;
        }
        CHECK(kept);  // and is kept with the conversation
    }

    // A table in an answer becomes a grid and a chart.
    {
        const std::string answer = "Here are the sales.\n\n| Month | Units | Revenue | Note |\n|:--|--:|--:|---|\n| Jan | 1,200 | $3,400.50 | slow |\n| Feb | 950 | $2,100 | |\n| Mar | 1,410 | $4,020 | best |\n\nAnd in code:\n```\n| a | b |\n|---|---|\n| 1 | 2 |\n```\n";
        const std::vector<TableData> found = tables::find(answer);
        CHECK(found.size() == 1);  // a table inside a code block is left alone
        if (found.size() == 1) {
            CHECK(found[0].headers == (std::vector<std::string>{"Month", "Units", "Revenue", "Note"}) && found[0].rows.size() == 3);
            CHECK(found[0].series.size() == 2 && found[0].series[0].name == "Units" && found[0].series[1].name == "Revenue");  // only columns that are all numbers are charted
            if (found[0].series.size() == 2) CHECK(found[0].series[0].values == (std::vector<double>{1200, 950, 1410}) && found[0].series[1].values == (std::vector<double>{3400.5, 2100, 4020}));
        }
        CHECK(tables::number("-12.5%") == std::optional<double>(-12.5) && !tables::number("12 apples"));
        CHECK(tables::find("| just | one row |\nno rule").empty());
        const std::string prose = tables::prose(answer);
        CHECK(prose.find("Here are the sales.") != std::string::npos && prose.find("| Jan |") == std::string::npos && prose.find("| a | b |") != std::string::npos);  // the table's own lines are left out, and code is kept
    }

    // An afterPlan hook runs first.
    {
        Sandbox box;
        box.write("mason.workflows.json", R"J({"version": 1, "workflows": {"note": {"executable": "sh", "arguments": ["-c", "echo planned >> plan.log; exit 1"], "events": ["afterPlan"]}}})J");
        const Workspace workspace(box.project.string());
        trust::accept(workspace.root(), box.home);
        // afterPlan runs once, before the model is asked, and its failure is told to the model.
        policies::command("hooks on", workspace, box.home);
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::Auto);
        ScriptedModel model;
        model.replies = {say("Nothing to do.")};
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, quiet);
        agent.set_hooks_need_sandbox(false);
        agent.run(session, "Look around");
        CHECK(box.read("plan.log") == "planned\n");
        CHECK(!model.seen.empty() && model.seen[0].back().content.find("The project's afterPlan hook failed before work began") != std::string::npos);
    }

    // Network is chosen per session, and a host can be always allowed.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::Auto);
        CHECK(network_settings::asks(session, box.home));  // with nothing set, commands in Auto ask before each new site
        network_settings::command("web", box.home);
        CHECK(!network_settings::asks(session, box.home));  // a session with no choice of its own follows the computer
        CHECK(network_settings::session_command("ask", session, box.home).rfind("This session: Commands in Auto and web_fetch/web_search ask before each new host. An answer lasts for that request", 0) == 0);
        CHECK(network_settings::asks(session, box.home) && !network_settings::asks(box.home));  // one session asking does not change the computer's setting
        CHECK(network_settings::session_command("", session, box.home).find("The computer's setting is web.") != std::string::npos);
        network_settings::session_command("web", session, box.home);
        CHECK(session.network == "web" && network_settings::session_command("", session, box.home).rfind("This session: Web only: commands in Auto are offline", 0) == 0);  // /network web says plainly what it means
        network_settings::session_command("computer ask", session, box.home);
        network_settings::session_command("off", session, box.home);
        CHECK(!network_settings::asks(session, box.home));  // a session can stay offline while the computer's setting asks
        network_settings::session_command("default", session, box.home);
        CHECK(session.network.empty() && network_settings::asks(session, box.home));  // /network default takes the computer's setting
        CHECK(network_settings::session_command("help", session, box.home).find("/network computer ask|web|off|default   The setting new sessions and Chat start with (default: ask)") != std::string::npos);
        session.network = "default";  // what the access picker saved for web only before 2.19 still reads as web only
        CHECK(network_settings::mode(session, box.home) == "web" && !network_settings::asks(session, box.home) && network_settings::web(session, box.home));
        session.network.clear();
        store.save(session);
        ApprovalRules rules(box.home, session.workspace);
        rules.add("network", "registry.npmjs.org");
        CHECK(network_settings::always_allowed(box.home, session.workspace) == std::set<std::string>{"registry.npmjs.org"});
        std::vector<std::string> asked;
        ScriptedModel model;
        Agent agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request.subject); return false; }, quiet);
        NetworkRelay* relay = agent.relay_for(session);
        CHECK(relay != nullptr);
        if (relay && shell::run("command -v python3", Workspace(box.project.string()), false, 10).exit_code == 0) {
            box.write("ask.py", "import socket,sys\ns=socket.socket(socket.AF_UNIX)\ns.settimeout(20)\ns.connect(sys.argv[1])\ns.sendall(('CONNECT '+sys.argv[2]+':443 HTTP/1.1\\r\\n\\r\\n').encode())\ntry:\n  print(s.recv(64).decode('latin-1'))\nexcept Exception:\n  print('no answer')\n");
            const Workspace workspace(box.project.string());
            const std::string longer = shell::run("python3 ask.py " + shell::quote(relay->socket_path().string()) + " registry.npmjs.org.evil.example", workspace, false, 40).output;
            CHECK(longer.rfind("HTTP/1.1 403", 0) == 0);  // a longer name that starts the same is not the allowed host
            CHECK(asked == std::vector<std::string>{"registry.npmjs.org.evil.example"});
            shell::run("python3 ask.py " + shell::quote(relay->socket_path().string()) + " registry.npmjs.org", workspace, false, 40);
            CHECK(asked == std::vector<std::string>{"registry.npmjs.org.evil.example"});  // the always-allowed host was not asked about
        }
    }

    // A chat carries its reasoning level, output limit and pinned reference.
    {
        Sandbox box;
        ChatStore chats(box.home);
        ChatConversation conversation = chats.create();
        CHECK(chat::extra_body(conversation).empty());  // nothing is added unless the user asked for it
        chat::configure(conversation, "low", 900, "Refunds are allowed within 30 days.");
        const json body = chat::extra_body(conversation);
        CHECK(body["max_tokens"] == 900 && body["thinking_budget_tokens"] == 512 && body["chat_template_kwargs"]["enable_thinking"] == true);
        ScriptedModel model;
        model.replies = {say("Within 30 days."), say("Still 30 days.")};
        chat::send(conversation, "When can I get a refund?", {}, model, chats, [](const std::string&) {}, nullptr);
        CHECK(model.seen[0].front().content.find("Refunds are allowed within 30 days.") != std::string::npos);  // the reference goes with the message
        chat::configure(conversation, "off", 0, "");
        CHECK(chat::extra_body(conversation)["reasoning_effort"] == "none" && !chat::extra_body(conversation).contains("max_tokens"));
        chat::send(conversation, "And now?", {}, model, chats, [](const std::string&) {}, nullptr);
        CHECK(model.seen[1].front().content.find("Refunds are allowed") == std::string::npos);  // a removed reference is no longer sent
        bool refused = false;
        try { chat::configure(conversation, "extreme", 0, ""); } catch (const Error&) { refused = true; }
        CHECK(refused);
        ChatStore again(box.home);
        CHECK(!again.conversations().empty() && again.conversations()[0].reasoning == "off");  // the choice is kept with the conversation
    }

    // A job runs in the background and stops when the request ends.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        std::vector<std::string> asked;
        ScriptedModel model;
        model.replies = {call("start_job", {{"command", "for i in 1 2 3; do echo tick $i; sleep 0.1; done"}}), say("placeholder"), call("start_job", {{"command", "sleep 60"}}), say("Started.")};
        // The second step polls the job the first step started, using the id it returned.
        model.on_request = [&](size_t number) {
            if (number != 2) return;
            const std::string started = model.seen.back().back().content;  // "Started job ID. Read it ..."
            const std::string id = started.substr(12, 8);
            model.replies[0] = call("poll_job", {{"id", id}, {"wait_ms", 3000}});
        };
        Agent agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request.tool); return true; }, quiet);
        const auto began = std::chrono::steady_clock::now();
        agent.run(session, "Start them");
        CHECK(session.state == "Completed" && asked == (std::vector<std::string>{"start_job", "start_job"}));  // starting a job asks, like any command outside Auto
        const std::string polled = session.activities.size() > 1 ? session.activities[1].result : "";
        CHECK(polled.find("exited 0") != std::string::npos && polled.find("tick 1") != std::string::npos && polled.find("tick 3") != std::string::npos);
        CHECK(agent.jobs_empty());  // every job is stopped when the request ends
        CHECK(std::chrono::steady_clock::now() - began < std::chrono::seconds(20));  // the 60 second job did not hold the request open
    }

    // Project workflows and skills are offered only when the project has them.
    {
        Sandbox box;
        SessionStore store(box.home);
        const Workspace workspace(box.project.string());
        Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
        auto names = [&](const Session& item) {
            std::vector<std::string> found;
            for (const ToolSpec& tool : Agent::extra_tools(item, workspace)) found.push_back(tool.name);
            return found;
        };
        auto has = [](const std::vector<std::string>& list, const char* name) { return std::find(list.begin(), list.end(), name) != list.end(); };
        CHECK(!has(names(session), "run_workflow") && !has(names(session), "read_skill"));
        box.write("mason.workflows.json", R"({"version": 1, "workflows": {"stamp": {"executable": "sh", "arguments": ["-c", "printf done > stamp.txt; echo \"it's stamped\""]}}})");
        box.write(".mason/skills/release/SKILL.md", "---\ndescription: How we cut a release\n---\nTag, then publish.");
        CHECK(has(names(session), "run_workflow") && has(names(session), "read_skill"));
        CHECK(workflows::command_line({"sh", {"-c", "echo it's"}, "src", {}}) == R"(cd 'src' && 'sh' '-c' 'echo it'\''s')");

        std::vector<std::string> asked;
        ScriptedModel model;
        model.replies = {call("read_skill", {{"name", "release"}}), call("run_workflow", {{"name", "stamp"}}), call("run_workflow", {{"name", "missing"}}), say("Done.")};
        Agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request.subject); return true; }, quiet).run(session, "Release it");
        CHECK(model.seen[0][0].content.find("- release: How we cut a release\nCall read_skill with the name before doing work a skill covers.") != std::string::npos);  // the model is told which skills exist
        CHECK(session.activities.size() == 3 && session.activities[0].result.find("Tag, then publish.") != std::string::npos);
        CHECK(asked == std::vector<std::string>{"workflow stamp"});
        CHECK(session.activities[1].state == "completed" && session.activities[1].result.find("it's stamped") != std::string::npos && session.activities[1].result.find("stamp.txt") != std::string::npos);
        CHECK(session.activities[2].state == "failed");
        CHECK(session.turns[0].changes.size() == 1 && session.turns[0].changes[0].path == "stamp.txt");  // what a workflow changes can be undone

        Session reading = store.create(workspace.root(), Permission::ReadOnly);
        reading.ask_only = true;
        // browse_page and view_design are offered wherever a browser is installed, which depends on the computer.
        std::vector<std::string> offered = names(reading);
        offered.erase(std::remove_if(offered.begin(), offered.end(), [](const std::string& name) { return name == "browse_page" || name == "view_design"; }), offered.end());
        CHECK(offered == (std::vector<std::string>{"git_status", "delegate_readonly", "ask_user", "request_access", "suggest_note", "find_symbol", "read_skill", "web_fetch", "web_search"}));  // no editing, job or workflow tools; reading the web changes nothing
        box.write("mason.workflows.json", "{\"version\": 2}");
        CHECK_THROWS(workflows::load(workspace));
    }
}

// A full-screen quad whose colour follows the screen position: many colours.
static const char* const kDrawingWebgl = R"html(<!doctype html><html><body style="margin:0;background:#000"><canvas id="sea" width="320" height="200" style="width:100vw;height:100vh;display:block"></canvas><script>
const c=document.getElementById('sea'),gl=c.getContext('webgl');
const vs='attribute vec2 p;varying vec2 uv;void main(){uv=p*0.5+0.5;gl_Position=vec4(p,0.0,1.0);}';
const fs='precision mediump float;varying vec2 uv;uniform float t;void main(){float w=0.5+0.1*sin(uv.x*20.0+t);gl_FragColor=vec4(0.1,0.2+0.3*uv.y,uv.y>w?0.3:0.7,1.0);}';
function sh(type,src){const s=gl.createShader(type);gl.shaderSource(s,src);gl.compileShader(s);return s;}
const pr=gl.createProgram();gl.attachShader(pr,sh(gl.VERTEX_SHADER,vs));gl.attachShader(pr,sh(gl.FRAGMENT_SHADER,fs));gl.linkProgram(pr);gl.useProgram(pr);
const b=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,b);gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,1,-1,-1,1,1,1]),gl.STATIC_DRAW);
const loc=gl.getAttribLocation(pr,'p');gl.enableVertexAttribArray(loc);gl.vertexAttribPointer(loc,2,gl.FLOAT,false,0,0);
const tl=gl.getUniformLocation(pr,'t');
function frame(ms){gl.viewport(0,0,c.width,c.height);gl.uniform1f(tl,ms*0.001);gl.drawArrays(gl.TRIANGLE_STRIP,0,4);requestAnimationFrame(frame);}requestAnimationFrame(frame);
</script></body></html>)html";

// The shape of a real model's page: a projection matrix that is never set, so every vertex collapses and the canvas stays black.
static const char* const kBlackWebgl = R"html(<!doctype html><html><body style="margin:0;background:#000"><canvas id="moonlight" width="320" height="200" style="width:100vw;height:100vh;display:block"></canvas><p style="position:absolute;top:20px;left:20px;color:#fff">Moonlight</p><script>
const c=document.getElementById('moonlight'),gl=c.getContext('webgl');
const vs='attribute vec4 p;uniform mat4 m;void main(){gl_Position=m*p;}';
const fs='precision mediump float;void main(){gl_FragColor=vec4(0.8,0.8,1.0,1.0);}';
function sh(type,src){const s=gl.createShader(type);gl.shaderSource(s,src);gl.compileShader(s);return s;}
const pr=gl.createProgram();gl.attachShader(pr,sh(gl.VERTEX_SHADER,vs));gl.attachShader(pr,sh(gl.FRAGMENT_SHADER,fs));gl.linkProgram(pr);gl.useProgram(pr);
const b=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,b);gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,1,-1,-1,1,1,1]),gl.STATIC_DRAW);
const loc=gl.getAttribLocation(pr,'p');gl.enableVertexAttribArray(loc);gl.vertexAttribPointer(loc,2,gl.FLOAT,false,0,0);
function frame(){gl.clearColor(0,0,0,1);gl.clear(gl.COLOR_BUFFER_BIT);gl.drawArrays(gl.TRIANGLE_STRIP,0,4);requestAnimationFrame(frame);}frame();
</script></body></html>)html";

static void test_browser() {
    Sandbox box;
    box.write("site/index.html", "<!DOCTYPE html><title>Counter</title><input id=\"name\" placeholder=\"Name\"><button onclick=\"add()\">Add</button><p id=\"out\">Total 0</p>"
                                 "<script>var n=0;function add(){n++;document.getElementById('out').textContent='Total '+n+' for '+document.getElementById('name').value}</script>");
    box.write("site/broken.html", "<title>Broken</title><p>Shown</p><script>missing()</script>");
    box.write("site/app.js", "var x = 1;");
    box.write("notes.txt", "plain");
    fs::path outside = box.base / "secret.html";
    std::ofstream(outside) << "<p>secret</p>";
    const Workspace workspace(box.project.string());

    // The server sends project files only, and pages record errors from their first script on.
    const browser::Reply page = browser::respond("/site/index.html?x=1", workspace);
    CHECK(page.status == 200 && starts_with(page.content_type, "text/html") && page.body.find("<!DOCTYPE html><script>window.__masonErrors") == 0);
    CHECK(browser::respond("/site/broken.html", workspace).body.find("<script>window.__masonErrors") == 0);
    CHECK(browser::respond("/site/", workspace).status == 200);
    CHECK(browser::respond("/site/app.js", workspace).body == "var x = 1;" && starts_with(browser::respond("/site/app.js", workspace).content_type, "text/javascript"));
    CHECK(browser::respond("/__mason/harness?page=x", workspace).body.find("mason-result") != std::string::npos);
    CHECK(browser::respond("/../secret.html", workspace).status == 404);
    CHECK(browser::respond("/%2e%2e/secret.html", workspace).status == 404);
    CHECK(browser::respond("/site/missing.html", workspace).status == 404);

    // The report names the page a step led to (docs/design/review-fixes.md §7).
    browser::Result led;
    led.title = "About us";
    led.steps = {{"click", true, "the page is now about.html"}, {"expect_text", true, ""}, {"hover", false, "nothing on the page matches"}};
    CHECK(starts_with(browser::report(led, "index.html"), "FAILED: index.html  ·  title: About us\n1. click: ok (the page is now about.html)\n2. expect_text: ok\n3. hover: FAILED (nothing on the page matches)\n"));

    if (browser::find().empty()) {
        std::cout << "  (no browser on this computer: the real-browser part was not run)\n";
        return;
    }
    CHECK_THROWS(browser::run(workspace, "notes.txt"));
    CHECK_THROWS(browser::run(workspace, "../secret.html"));

    const json steps = json::array({{{"action", "fill"}, {"selector", "#name"}, {"value", "Ada"}}, {{"action", "click"}, {"text", "Add"}}, {{"action", "click"}, {"text", "Add"}},
                                    {{"action", "expect_text"}, {"text", "Total 2 for Ada"}}, {{"action", "expect_no_text"}, {"text", "Total 0"}}});
    const browser::Result good = browser::run(workspace, "site/index.html", steps);
    CHECK(good.passed() && good.title == "Counter" && good.steps.size() == 5 && good.text.find("Total 2 for Ada") != std::string::npos);
    CHECK(starts_with(browser::report(good, "site/index.html"), "PASSED: site/index.html"));
    CHECK(good.controls == (std::vector<std::string>{"#name | input | Name", "button | button | Add"}));
    CHECK(browser::report(good, "site/index.html").find("Controls (selector | kind | label):\n  #name | input | Name") != std::string::npos);

    const browser::Result missing = browser::run(workspace, "site/index.html", json::array({{{"action", "click"}, {"text", "Remove"}}, {{"action", "expect_text"}, {"text", "never"}}}));
    CHECK(!missing.passed() && missing.steps.size() == 1 && !missing.steps[0].ok);

    const browser::Result broken = browser::run(workspace, "site/broken.html");
    CHECK(!broken.passed() && broken.errors.size() == 1 && broken.errors[0].find("missing") != std::string::npos && broken.text.find("Shown") != std::string::npos);

    // A page may open another one (docs/design/review-fixes.md §7): the steps go on with the page that is there then, the
    // step says which one, and what the page before it reported stays.
    box.write("away/index.html", "<!doctype html><title>Home</title><h1>Home</h1><a href='about.html'>About</a> <a href='https://elsewhere.example/'>Away</a><script>throw new Error('home is broken')</script>");
    box.write("away/about.html", "<!doctype html><title>About us</title><h1>About us</h1><p>Since 1998</p>");
    box.write("away/soon.html", "<!doctype html><title>Soon</title><p>On the way</p><script>console.log('on the way');setTimeout(() => location.href = 'about.html', 400)</script>");
    const browser::Result followed = browser::run(workspace, "away/index.html", json::array({{{"action", "click"}, {"text", "About"}}, {{"action", "expect_text"}, {"text", "Since 1998"}}}));
    CHECK(followed.steps.size() == 2 && followed.steps[0].ok && followed.steps[0].detail == "the page is now away/about.html" && followed.steps[1].ok && followed.title == "About us");
    CHECK(!followed.passed() && followed.errors.size() == 1 && followed.errors[0].find("home is broken") != std::string::npos);
    const browser::Result moved = browser::run(workspace, "away/soon.html", json::array({{{"action", "wait"}, {"ms", 900}}, {{"action", "expect_heading"}, {"text", "About us"}}}));
    CHECK(moved.passed() && moved.steps.size() == 2 && moved.steps[0].detail == "the page is now away/about.html" && moved.console == std::vector<std::string>{"log: on the way"});
    // A page outside the project is not followed, and the step says so.
    const browser::Result gone = browser::run(workspace, "away/index.html", json::array({{{"action", "click"}, {"text", "Away"}}, {{"action", "expect_text"}, {"text", "Home"}}}));
    CHECK(gone.steps.size() == 1 && !gone.steps[0].ok && gone.steps[0].detail == "The page navigated away from the project.");
    CHECK(std::none_of(gone.errors.begin(), gone.errors.end(), [](const std::string& error) { return error.find("could not run") != std::string::npos; }));

    // Scroll, press a key, hover, the console, and a picture of the page (computer-use.md §6).
    box.write("site/keys.html", "<!DOCTYPE html><title>Keys</title><input id=\"q\"><p id=\"said\">none</p><button id=\"tip\">Tip</button><p id=\"hint\"></p>"
                                "<div style=\"height:3000px\"></div><p id=\"end\">The end</p>"
                                "<script>console.log('ready', 1);console.warn('careful');document.getElementById('q').addEventListener('keydown',function(e){document.getElementById('said').textContent='key '+e.key});"
                                "document.getElementById('tip').addEventListener('mouseover',function(){document.getElementById('hint').textContent='hovered'});"
                                "window.addEventListener('scroll',function(){document.title='Scrolled'})</script>");
    const fs::path picture = box.base / "page.png";
    const json more = json::array({{{"action", "press"}, {"selector", "#q"}, {"key", "Escape"}}, {{"action", "expect_text"}, {"text", "key Escape"}}, {{"action", "hover"}, {"selector", "#tip"}},
                                   {{"action", "expect_text"}, {"text", "hovered"}}, {{"action", "scroll"}, {"selector", "#end"}}, {{"action", "screenshot"}}});
    CHECK(browser::wants_screenshot(more) && !browser::wants_screenshot(steps));
    const browser::Result keyed = browser::run(workspace, "site/keys.html", more, nullptr, picture);
    CHECK(keyed.passed() && keyed.steps.size() == 6);
    CHECK(keyed.console == (std::vector<std::string>{"log: ready 1", "warn: careful"}) && browser::report(keyed, "site/keys.html").find("Console:") != std::string::npos);
    std::error_code no_picture;
    CHECK(fs::exists(picture, no_picture) && read_file(picture).substr(1, 3) == "PNG");

    // The agent asks before opening a page outside Auto, and reports a failing page as failed.
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::ReviewEdits);
    ScriptedModel model;
    model.replies = {call("check_page", {{"path", "site/index.html"}, {"steps_json", "[{\"action\":\"click\",\"text\":\"Add\"},{\"action\":\"expect_text\",\"text\":\"Total 1\"}]"}}),
                     call("check_page", {{"path", "site/broken.html"}, {"steps_json", "[]"}}), say("Checked.")};
    std::vector<std::string> asked;
    Agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request.subject); return true; }, [](const AgentEvent&) {}).run(session, "Check the pages");
    CHECK(asked == std::vector<std::string>{"site/index.html", "site/broken.html"});
    CHECK(session.activities.size() == 2 && session.activities[0].state == "completed" && session.activities[1].state == "failed");
    CHECK(session.activities[1].result.find("Script errors:") != std::string::npos);

    // A WebGL page that draws passes a canvas check; one whose canvas stays black fails it, by name. Software WebGL
    // (SwiftShader) must be available for either to be checked at all.
    box.write("site/sea.html", kDrawingWebgl);
    box.write("site/black.html", kBlackWebgl);
    const browser::Result sea = browser::run(workspace, "site/sea.html", json::array({{{"action", "expect_canvas"}}}));
    CHECK(sea.passed() && sea.steps.size() == 1 && std::regex_match(sea.steps[0].detail, std::regex(R"(canvas #sea draws (?:[2-9]|[1-5][0-9]|6[0-3]|64\+) colours)")));
    std::cout << "  expect_canvas on site/sea.html: " << (sea.steps.empty() ? std::string("no step") : sea.steps[0].detail) << "\n";
    if (!sea.passed() || sea.steps.empty()) std::cerr << "  sea.html: " << browser::report(sea, "site/sea.html") << "\n";
    const browser::Result black = browser::run(workspace, "site/black.html", json::array({{{"action", "expect_canvas"}}}));
    CHECK(!black.passed() && black.steps.size() == 1 && black.steps[0].detail.find("shows a single colour") != std::string::npos);
}

static void test_planning() {
    const auto approve = [](const ApprovalRequest&) { return true; };
    const auto quiet = [](const AgentEvent&) {};
    const auto states = [](const Workspace& workspace, const std::vector<Milestone>& plan) {
        std::vector<std::string> found;
        for (const MilestoneStatus& status : milestones::inspect(workspace, plan)) found.push_back(status.state);
        return found;
    };
    using Names = std::vector<std::string>;

    // Comments travel with the next request while their files are unchanged.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
        CHECK_THROWS(review::comment(workspace, "calc.py", 3, "x"));
        CHECK_THROWS(review::comment(workspace, "calc.py", 1, "  "));
        const ReviewComment made = review::comment(workspace, "calc.py", 2, "This subtracts.");
        CHECK(made.quote == "    return a - b");
        const ReviewComment removed = review::comment(workspace, "calc.py", 7, "Why was this removed?", std::string("old()"));
        CHECK(review::location(removed) == "calc.py · original line 7");
        session.comments = {made, removed};
        ScriptedModel model;
        model.replies = {say("Fixed."), say("Again.")};
        Agent(store, model, approve, quiet).run(session, "Fix it");
        const std::string sent = model.seen[0].back().content;
        CHECK(starts_with(sent, "Fix it\ncalc.py · updated line 2 (return a - b) — This subtracts.\ncalc.py · original line 7 (old()) — Why was this removed?"));
        CHECK(session.comments.empty() && session.turns[0].request == sent);

        session.comments = {review::comment(workspace, "calc.py", 1, "Rename it.")};
        box.write("calc.py", "def add(a, b):\n    return a + b\n");
        Agent(store, model, approve, quiet).run(session, "");
        CHECK(session.state == "Failed" && session.detail.find("changed since the comment was written") != std::string::npos && session.comments.size() == 1);
        session.comments = {review::comment(workspace, "calc.py", 1, "Rename it.")};
        store.save(session);
        CHECK(SessionStore(box.home).sessions().front().comments.size() == 1);  // comments are saved with the session
        Agent(store, model, approve, quiet).run(session, " ");
        CHECK(session.state == "Completed" && starts_with(model.seen[1].back().content, "Address these review comments.\ncalc.py · updated line 1"));

        // The typed form.
        CHECK(starts_with(review::command("", workspace, session), "No comments are waiting."));
        CHECK_THROWS(review::command("calc.py nothing", workspace, session));
        CHECK(review::command("calc.py:2 Use plus here.", workspace, session) == "Noted on calc.py · updated line 2: return a + b");
        CHECK(starts_with(review::command("", workspace, session), "1. calc.py · updated line 2 — Use plus here."));
        CHECK(review::command("remove 1", workspace, session) == "Dropped the comment on calc.py · updated line 2." && session.comments.empty());
    }

    // Milestones follow the files they cover.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        box.write("mason.workflows.json", R"({"version": 1, "workflows": {"tests": {"executable": "sh", "arguments": ["-c", "grep -q 'a + b' calc.py"]}}})");
        std::vector<Milestone> plan;
        Milestone first;
        first.title = "Add works"; first.decision = "Use +"; first.files = {"./calc.py"}; first.workflow = "tests";
        Milestone bad = first;
        bad.id = new_id(); bad.title = "";
        CHECK_THROWS(milestones::put(workspace, plan, bad));
        bad.title = "Outside"; bad.files = {"../x"};
        CHECK_THROWS(milestones::put(workspace, plan, bad));
        plan = milestones::put(workspace, plan, first);
        CHECK(plan[0].files == Names{"calc.py"});
        Milestone second;
        second.title = "Docs"; second.files = {"calc.py"}; second.depends_on = {first.id};
        plan = milestones::put(workspace, plan, second);
        first.depends_on = {second.id};
        CHECK_THROWS(milestones::put(workspace, plan, first));  // a circle is refused
        CHECK(states(workspace, plan) == (Names{"Ready", "Blocked"}));
        CHECK(milestones::context(workspace, plan).find("Next: Add works") != std::string::npos);

        CHECK_THROWS(milestones::check(workspace, plan[0], plan, false, false, ""));  // Mason may not run the workflow
        CHECK_THROWS(milestones::check(workspace, plan[0], plan, true, false, ""));   // the workflow fails
        CHECK_THROWS(milestones::check(workspace, plan[1], plan, true, false, "Looks right"));  // blocked by its prerequisite
        box.write("calc.py", "def add(a, b):\n    return a + b\n");
        plan[0].receipt = milestones::check(workspace, plan[0], plan, true, false, "");
        CHECK(states(workspace, plan) == (Names{"Verified", "Ready"}));
        CHECK_THROWS(milestones::check(workspace, plan[1], plan, true, false, ""));  // a manual check needs an observation
        plan[1].receipt = milestones::check(workspace, plan[1], plan, false, false, "Read the docstring.");
        CHECK(states(workspace, plan) == (Names{"Verified", "Reviewed"}));
        box.write("calc.py", "def add(a, b):\n    return a + b  # sum\n");
        CHECK(states(workspace, plan) == (Names{"Needs recheck", "Blocked"}));
        plan = milestones::remove(plan[0].id, plan);
        CHECK(plan.size() == 1 && states(workspace, plan) == (Names{"Ready"}));

        // The model is told the plan, and the plan is saved with the session.
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::ReadOnly);
        session.milestones = plan;
        ScriptedModel model;
        model.replies = {say("Ok.")};
        Agent(store, model, approve, quiet).run(session, "What is next?");
        CHECK(model.seen[0].back().content.find("The user's saved milestones") != std::string::npos && model.seen[0].back().content.find("- Docs [Ready]") != std::string::npos);
        const std::vector<Session> saved = SessionStore(box.home).sessions();
        CHECK(saved.front().milestones.size() == 1 && saved.front().milestones[0].title == "Docs");

        // The typed form, in a folder the user trusts.
        trust::accept(workspace.root(), box.home);
        Session typed = store.create(workspace.root(), Permission::ReviewEdits);
        box.write("mason.workflows.json", R"({"version": 1, "workflows": {"tests": {"executable": "sh", "arguments": ["-c", "true"]}}})");
        CHECK(milestones::command("add Add works | calc.py | workflow tests | decision Use plus", workspace, typed, box.home) == "Added milestone 1: Add works");
        milestones::command("add Documented | calc.py | after 1", workspace, typed, box.home);
        CHECK_THROWS(milestones::command("add Bad | calc.py | workflow missing", workspace, typed, box.home));
        const std::string listed = milestones::command("", workspace, typed, box.home);
        CHECK(listed.find("1. [Ready] Add works  ·  calc.py  ·  workflow tests") != std::string::npos && listed.find("2. [Blocked] Documented  ·  calc.py  ·  after 1") != std::string::npos);
        CHECK_THROWS(milestones::command("check 1", workspace, typed, box.home));  // outside Auto a workflow needs a saved rule
        ApprovalRules(box.home, typed.workspace).add("run_workflow", "workflow tests");
        CHECK(milestones::command("check 1", workspace, typed, box.home) == "Add works: Verified.");
        CHECK(milestones::command("check 2 Read it through.", workspace, typed, box.home) == "Documented: Reviewed.");
        milestones::command("remove 1", workspace, typed, box.home);
        CHECK(typed.milestones.size() == 1 && typed.milestones[0].title == "Documented" && typed.milestones[0].depends_on.empty());
    }

}

static void test_transformers() {
    // A stand-in for Python: it writes the status file the real server writes, then serves the stub model.
    Sandbox box;
    const fs::path folder = box.base / "hub" / "models--acme--tiny-coder" / "snapshots" / "abc", scripts = box.base / "scripts";
    fs::create_directories(folder);
    fs::create_directories(scripts);
    for (const char* name : {"config.json", "tokenizer_config.json", "tokenizer.json"}) std::ofstream(folder / name) << "{}";
    std::ofstream(folder / "model.safetensors") << std::string(4096, '\0');
    std::ofstream(scripts / "Serve-Transformers.py") << "# stand-in";
    const fs::path stub = fs::path(__FILE__).parent_path().parent_path().parent_path() / "macos" / "Tests" / "stub-model.py";
    const fs::path python = box.base / "fake-python";
    std::ofstream(python) << "#!/bin/sh\n"
                             "while [ $# -gt 0 ]; do case \"$1\" in --model-id) id=\"$2\"; shift;; --port) port=\"$2\"; shift;; --manifest) manifest=\"$2\"; shift;; --model-dir) dir=\"$2\"; shift;; --check-only) check=1;; esac; shift; done\n"
                             "if [ -f \"$dir/broken\" ]; then printf '{\"status\": \"Tokenizer files are missing. Use the complete local model folder.\", \"error\": true}' > \"$manifest\"; exit 1; fi\n"
                             "printf '{\"status\": \"Setup ready.\", \"contextTokens\": 2048}' > \"$manifest\"\n"
                             "[ -n \"$check\" ] && exit 0\n"
                             "STUB_NAME=\"$id\" exec python3 '" + stub.string() + "' \"$port\"\n";
    fs::permissions(python, fs::perms::owner_all);
    setenv("MASON_TRANSFORMERS_DIR", scripts.c_str(), 1);
    setenv("MASON_PYTHON", python.c_str(), 1);
    setenv("MASON_DATA_HOME", (box.base / "data").c_str(), 1);

    const std::vector<LocalModel> listed = scan_models({{ModelFolder::Kind::Usual, "Hugging Face", box.base / "hub"}});
    CHECK(listed.size() == 1 && listed[0].name == "acme/tiny-coder" && listed[0].transformers && listed[0].startable() && listed[0].bytes == 4096);
    CHECK(listed[0].verdict() == "Coding agent · Transformers weights · runs through Python with PyTorch");
    CHECK_THROWS(transformers::model_at(box.base.string()));  // a folder without weights is not a model
    CHECK(transformers::model_at(folder.string()).name == "acme/tiny-coder");
    if (listed.empty() || !fs::exists(stub) || access("/usr/bin/python3", X_OK) != 0) {
        std::cout << "  (python3 or the stub model is missing: serving was not run)\n";
    } else {
        CHECK(starts_with(transformers::check(listed[0]), "Setup ready. Context: 2048 tokens."));
        {
            const std::unique_ptr<ModelServer> server = ModelServer::start(listed[0], "", 0, false, nullptr);
            CHECK(server->context == 2048);  // the context the server settled on
            const auto names = OpenAIClient::models(server->endpoint.url);
            CHECK(names && *names == std::vector<std::string>{server->endpoint.model});
            const std::string url = server->endpoint.url;
            server->stop();
            bool gone = false;
            for (int i = 0; i < 40 && !gone; i++) {
                gone = !OpenAIClient::models(url, "", 0.3);
                if (!gone) std::this_thread::sleep_for(std::chrono::milliseconds(200));
            }
            CHECK(gone);  // stopping ends the Python process
        }
        // What the Python program reports is what the user is told.
        std::ofstream(folder / "broken") << "";
        std::string said;
        try { ModelServer::start(listed[0], "", 0, false, nullptr); } catch (const Error& error) { said = error.what(); }
        CHECK(said == "Tokenizer files are missing. Use the complete local model folder.");
    }
    unsetenv("MASON_TRANSFORMERS_DIR");
    unsetenv("MASON_PYTHON");
    unsetenv("MASON_DATA_HOME");
}

/// A screen of 2560 × 1600 with four apps side by side, for computer use: Paint (Full) on the left, a terminal (click
/// only) top right, a browser (view only) bottom right, and a corner of Mason's own window.
struct FakeComputer : computer::Driver {
    struct Window {
        computer::App app;
        computer::Rect place;
    };
    std::vector<Window> windows;
    computer::Image screen{2560, 1600, std::string(2560 * 1600 * 3, '\x80')};
    std::vector<std::string> log;
    std::string typed, clipboard;
    std::string focus = "paint";
    bool password = false, hidden = false, restored = false;
    std::function<void()> escape;
    FakeComputer() {
        computer::App paint{"org.example.Paint.desktop", "Paint"};
        paint.icon = "applications-graphics";
        computer::App terminal{"org.example.Terminal.desktop", "Terminal"};
        computer::classify(terminal, "System;TerminalEmulator;", "");
        computer::App browser{"org.example.Browser.desktop", "Browser"};
        computer::classify(browser, "Network;WebBrowser;", "x-scheme-handler/https;");
        computer::App mason{"site.masonagent.MasonAgent.desktop", "Mason"};
        mason.mason = true;
        windows = {{paint, {0, 0, 1280, 1600}}, {terminal, {1280, 0, 1280, 800}}, {browser, {1280, 800, 1280, 800}}, {mason, {0, 1400, 400, 200}}};
    }
    std::string unavailable() override { return ""; }
    std::vector<computer::Display> displays() override {
        computer::Display whole;
        whole.width = 2560;
        whole.height = 1600;
        return {whole};
    }
    computer::Image capture(const computer::Display&, const std::function<bool(const computer::App&)>& shown) override {
        computer::Image out = screen;
        for (const Window& window : windows) {
            if (shown(window.app)) continue;
            for (int y = window.place.y; y < window.place.y + window.place.height; y++) {
                for (int x = window.place.x; x < window.place.x + window.place.width; x++) out.rgb[(static_cast<size_t>(y) * 2560 + x) * 3] = 0x3a;
            }
        }
        return out;
    }
    std::optional<computer::App> app_at(int x, int y) override {
        for (auto it = windows.rbegin(); it != windows.rend(); ++it) {
            if (it->place.contains(x, y)) return it->app;
        }
        return std::nullopt;
    }
    std::optional<computer::App> focused() override {
        for (const Window& window : windows) {
            if (to_lower(window.app.name) == focus) return window.app;
        }
        return std::nullopt;
    }
    std::optional<computer::App> find_app(const std::string& name) override {
        for (const Window& window : windows) {
            if (to_lower(window.app.name) == to_lower(name)) return window.app;
        }
        if (to_lower(name) == "mail") return computer::App{"org.example.Mail.desktop", "Mail"};
        return std::nullopt;
    }
    std::pair<int, int> pointer() override { return {200, 300}; }
    void move(int x, int y) override { log.push_back("move " + std::to_string(x) + "," + std::to_string(y)); }
    void button(int which, bool down) override { log.push_back("button " + std::to_string(which) + (down ? " down" : " up")); }
    void wheel(const std::string& direction, int notches) override { log.push_back("wheel " + direction + " " + std::to_string(notches)); }
    void key(const std::string& keysym, bool down) override { log.push_back("key " + keysym + (down ? " down" : " up")); }
    void type(const std::string& text) override {
        typed += text;
        if (text == "stop now" && escape) escape();
    }
    bool focus_is_password() override { return password; }
    std::string name_at(int x, int y) override { return x >= 200 && x < 400 && y >= 200 && y < 400 ? "Rectangle" : ""; }
    bool hide_except(const std::function<bool(const computer::App&)>&) override { hidden = true; return true; }
    void restore() override { restored = true; }
    std::string read_clipboard() override { return clipboard; }
    void write_clipboard(const std::string& text) override { clipboard = text; }
    bool watch_escape(std::function<void()> pressed) override { escape = std::move(pressed); return true; }
    void unwatch_escape() override { escape = nullptr; }
    std::vector<computer::Control> controls(const computer::App& app) override {
        if (app.name != "Paint") return {};
        computer::Control save{"c1", "push button", "Save", "", true, false, false, {800, 800, 200, 80}};
        computer::Control secret{"c2", "password text", "Password", "hunter2", false, true, true, {800, 1000, 400, 60}};
        return {save, secret};
    }
    void act(const computer::App&, const computer::Control& control, const std::string& operation, const std::string& value) override { log.push_back("act " + control.id + " " + operation + " " + value); }
};

static void test_computer_use_engine() {
    using Names = std::vector<std::string>;
    // Kinds of app come from the .desktop file's categories, never from a list of names (§4.2).
    computer::App app{"x.desktop", "X"};
    computer::classify(app, "Network;WebBrowser;", "");
    CHECK(app.level == computer::Level::View && app.warning.empty() && computer::limit_line(app) == "View only: Mason can see X but not click or type.");
    computer::classify(app, "System;TerminalEmulator;", "");
    CHECK(app.level == computer::Level::Click && app.warning == computer::kWarnCommands && computer::limit_line(app) == "Click only: Mason can click and scroll here, not type.");
    computer::classify(app, "Development;IDE;TextEditor;", "");
    CHECK(app.level == computer::Level::Click);
    computer::classify(app, "GNOME;GTK;Utility;TextEditor;", "text/plain;");
    CHECK(app.level == computer::Level::Full && app.warning.empty() && computer::limit_line(app).empty());
    computer::classify(app, "GNOME;GTK;Utility;Core;FileManager;", "inode/directory;application/x-7z-compressed;");
    CHECK(app.level == computer::Level::Full && app.warning == computer::kWarnFiles);
    computer::classify(app, "GTK;Settings;DesktopSettings;", "");
    CHECK(app.warning == computer::kWarnSettings);

    // Keys read the same on every platform; on Linux cmd is Ctrl (§1).
    CHECK(computer::keysyms("ctrl+s") == (Names{"Control_L", "s"}) && computer::keysyms("cmd+S") == (Names{"Control_L", "s"}) && computer::keysyms("Return") == (Names{"Return"}));
    CHECK(computer::keysyms("shift+alt+F4") == (Names{"Shift_L", "Alt_L", "F4"}) && computer::keysyms("ctrl++") == (Names{"Control_L", "+"}) && computer::keysyms("pageup") == (Names{"Prior"}));
    CHECK_THROWS(computer::keysyms(""));
    CHECK(computer::key_label("ctrl+s") == "Ctrl+S" && computer::key_label("Return") == "Return" && computer::key_label("cmd+shift+z") == "Ctrl+Shift+Z");

    // Pictures fit inside 1280 × 800 keeping their shape, never scaled up (§3); a PNG is a PNG.
    const computer::Image big{2560, 1600, std::string(2560 * 1600 * 3, '\x10')};
    const computer::Image fitted = computer::fit(big, 1280, 800);
    CHECK(fitted.width == 1280 && fitted.height == 800 && fitted.rgb.size() == 1280u * 800 * 3 && fitted.rgb[0] == '\x10');
    CHECK(computer::fit(computer::Image{3000, 1000, std::string(3000 * 1000 * 3, 'a')}, 1280, 800).height == 427);
    CHECK(computer::fit(computer::Image{800, 600, std::string(800 * 600 * 3, 'a')}, 1280, 800).width == 800);
    const std::string png = computer::encode_png(computer::Image{2, 1, std::string("\xff\x00\x00\x00\xff\x00", 6)});
    CHECK(png.substr(0, 8) == std::string("\x89PNG\r\n\x1a\n", 8) && png.substr(12, 4) == "IHDR" && png.substr(16, 8) == std::string("\0\0\0\x02\0\0\0\x01", 8) && png.substr(png.size() - 8, 4) == "IEND");
    computer::Image changed = fitted;
    CHECK(computer::patch_difference(fitted, changed, 100, 100) == 0);
    for (int y = 70; y < 130; y++) for (int x = 70; x < 130; x++) changed.rgb[(static_cast<size_t>(y) * 1280 + x) * 3] = '\xff';
    CHECK(computer::patch_difference(fitted, changed, 100, 100) > 12 && computer::patch_difference(fitted, changed, 600, 600) == 0);
    CHECK(computer::crop(big, 2500, 1500, 100, 200).width == 60 && computer::crop(big, 2500, 1500, 100, 200).height == 100);

    // The settings file (§11.1): a missing file is all defaults; /computer reads and changes it.
    Sandbox box;
    computer::Settings settings = computer::Settings::load(box.home);
    CHECK(!settings.enabled && settings.always_allowed.empty() && settings.denied.empty() && settings.show_hidden_after);
    CHECK(computer::command("", box.home) == "Computer use: off\nAlways allowed: none\nDenied: none");
    CHECK(computer::command("on", box.home) == "Computer use: on" && computer::Settings::load(box.home).enabled);
    settings = computer::Settings::load(box.home);
    settings.always_allowed.push_back({"org.example.Paint.desktop", "Paint"});
    settings.denied.push_back({"org.example.Mail.desktop", "Mail"});
    settings.save(box.home);
    const json stored = json::parse(read_file(box.home / "computer-use.json"));
    CHECK(stored["enabled"] == true && stored["alwaysAllowed"][0]["id"] == "org.example.Paint.desktop" && stored["denied"][0]["name"] == "Mail" && stored["showHiddenAppsAfter"] == true);
    CHECK(computer::command("", box.home) == "Computer use: on\nAlways allowed: Paint\nDenied: Mail");
    CHECK(computer::command("forget paint", box.home) == "Forgot paint." && computer::Settings::load(box.home).always_allowed.empty());
    CHECK_THROWS(computer::command("forget Nothing", box.home));
    CHECK(computer::command("off", box.home) == "Computer use: off");

    // The tools (§11.2): none while off, only looking at Plan.
    const auto names = [](const std::vector<ToolSpec>& tools) {
        Names found;
        for (const ToolSpec& tool : tools) found.push_back(tool.name);
        return found;
    };
    CHECK(computer::tools(false, false).empty());
    CHECK(names(computer::tools(true, false)) == (Names{"computer", "app_find", "app_act", "request_app_access"}));
    CHECK(names(computer::tools(true, true)) == (Names{"computer", "app_find", "request_app_access"}));
    CHECK(computer::tools(true, true)[0].parameters["properties"]["actions"]["items"]["properties"]["action"]["enum"] == json({"screenshot", "zoom", "cursor_position", "switch_display"}));
    CHECK(computer::tools(true, false)[0].description == "See the screen and use apps the user allowed: click, type, press keys, scroll. Coordinates are pixels of the latest screenshot.");
    CHECK(computer::tools(true, false)[0].parameters["properties"]["actions"]["maxItems"] == 16);

    // The lock (§4.5): held by a live process, freed when that process is gone.
    CHECK(computer::take_lock(box.home, "s1") && computer::lock_holder(box.home)->session == "s1");
    CHECK(computer::take_lock(box.home, "s1") && !computer::take_lock(box.home, "s2"));
    computer::release_lock(box.home, "s1");
    CHECK(!computer::lock_holder(box.home));
    write_file_atomic(box.home / "computer-use.lock", json{{"pid", 999999}, {"session", "gone"}}.dump());
    CHECK(!computer::lock_holder(box.home) && computer::take_lock(box.home, "s3"));
    computer::release_lock(box.home, "s3");

    // The words (§11.3).
    CHECK(computer::not_allowed("Paint") == "Paint is not allowed this session. Call request_app_access first.");
    CHECK(computer::screen_changed(4, 5) == "The screen changed under (4, 5). Take a new screenshot." && computer::outside(4, 5) == "(4, 5) is outside the screenshot.");
    CHECK(computer::status_line("Paint") == "● Mason is using Paint · Esc to stop" && computer::used_label("Paint", 3) == "Used Paint · 3 steps" && computer::used_label("Paint", 1) == "Used Paint · 1 step");
}

static void test_computer_use_agent() {
    using Names = std::vector<std::string>;
    Sandbox box;
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
    auto driver = std::make_shared<FakeComputer>();
    std::vector<std::string> icons;
    const auto run = [&](ScriptedModel& model, const std::string& request, std::deque<int> answers, Names* asked = nullptr, bool images = true) {
        Agent agent(store, model,
                    [&](const ApprovalRequest& request) {
                        icons.push_back(request.icon);
                        if (asked) asked->push_back(request.title + (request.detail.empty() ? "" : " | " + replace_all(request.detail, "\n", " | ")));
                        const int answer = answers.empty() ? -1 : answers.front();
                        if (!answers.empty()) answers.pop_front();
                        if (request.chosen && answer >= 0) *request.chosen = answer;
                        return answer >= 0 && answer + 1 < static_cast<int>(request.choices.size());
                    },
                    [](const AgentEvent&) {});
        agent.set_computer(driver);
        agent.reads_images_override = images;
        agent.set_computer_shots(box.base / "shots");
        agent.run(session, request);
    };
    const auto actions = [](json list) { return call("computer", {{"actions", list}}); };
    const auto last = [&]() -> const Activity& { return session.activities.back(); };

    // While computer use is off the tools are not offered, and the model is told where to turn it on.
    ScriptedModel off;
    off.replies = {say("It is off.")};
    run(off, "Use the drawing app on my computer", {});
    CHECK(std::find(off.seen_tools[0].begin(), off.seen_tools[0].end(), "computer") == off.seen_tools[0].end());
    CHECK(off.seen[0].back().content.find(computer::kOff) != std::string::npos);

    computer::command("on", box.home);
    // The first use of an app asks, with the reason; Allow for this session lives in memory only (§4.1).
    ScriptedModel first;
    first.replies = {call("request_app_access", {{"app", "Paint"}, {"reason", "To draw the logo you asked for"}}), actions({{{"action", "screenshot"}}}),
                     actions({{{"action", "left_click"}, {"coordinate", {150, 150}}}, {{"action", "type"}, {"text", "hello"}}, {{"action", "key"}, {"text", "ctrl+s"}}}),
                     actions({{{"action", "left_click"}, {"coordinate", {700, 100}}}, {{"action", "type"}, {"text", "never"}}}),
                     actions({{{"action", "left_click"}, {"coordinate", {1300, 10}}}}), say("Drew it.")};
    Names asked;
    run(first, "Draw a logo in Paint", {0}, &asked);
    CHECK(std::find(first.seen_tools[0].begin(), first.seen_tools[0].end(), "computer") != first.seen_tools[0].end());
    CHECK(asked == (Names{"Let Mason use Paint? | To draw the logo you asked for"}) && icons == (Names{"applications-graphics"}));
    CHECK(computer::allowed_for_session(session.id, "org.example.Paint.desktop") && computer::Settings::load(box.home).always_allowed.empty());
    const size_t base = session.activities.size() - 5;
    CHECK(session.activities[base].state == "completed" && session.activities[base].subject == "Paint\nAllowed Paint for this session");
    // The screenshot goes to a model that reads images; other apps were hidden at the first action.
    CHECK(session.activities[base + 1].subject == "Paint\nTook a screenshot" && starts_with(session.activities[base + 1].result, "1. screenshot: done\nScreen 1280×800 (display 1 of 1). Front app: Paint."));
    bool picture = false;
    for (const ChatMessage& message : session.messages) picture = picture || (!message.images.empty() && starts_with(message.images[0], "data:image/png;base64,"));
    CHECK(picture && driver->hidden && fs::exists(session.activities[base + 1].image) && fs::path(session.activities[base + 1].image).filename() == "shot-0001.png");
    // Coordinates are the screenshot's pixels, mapped to the screen (×2 here); clicks name what they hit.
    CHECK(std::find(driver->log.begin(), driver->log.end(), "move 300,300") != driver->log.end() && driver->typed == "hello");
    CHECK(std::find(driver->log.begin(), driver->log.end(), "key Control_L down") != driver->log.end() && std::find(driver->log.begin(), driver->log.end(), "key s up") != driver->log.end());
    CHECK(session.activities[base + 2].subject == "Paint\nClicked Rectangle\nTyped hello\nPressed Ctrl+S");
    CHECK(starts_with(session.activities[base + 2].result, "1. left_click (150, 150) in Paint: done\n2. type in Paint: done\n3. key ctrl+s in Paint: done\nScreen 1280×800"));
    // An app not allowed is refused, and the rest of the batch is not run (§11.3).
    CHECK(session.activities[base + 3].state == "failed" && starts_with(session.activities[base + 3].result, "1. left_click in Terminal: failed — Terminal is not allowed this session. Call request_app_access first.\n2. type: not run (an earlier action failed)"));
    CHECK(session.activities[base + 3].subject == "Paint\n✕ Terminal is not allowed this session. Call request_app_access first." && driver->typed == "hello");
    CHECK(session.activities[base + 4].result.find("(1300, 10) is outside the screenshot.") != std::string::npos);
    // The request ended: hidden apps came back, the lock is free, the strip ended.
    CHECK(driver->restored && !computer::lock_holder(box.home));
    // The thread groups the steps: "Used Paint · 8 steps".
    const std::vector<scenes::Scene> grouped = scenes::group(std::vector<Activity>(session.activities.begin() + static_cast<long>(base), session.activities.end()));
    CHECK(grouped.size() == 1 && grouped[0].kind == scenes::Kind::Computer && scenes::label(grouped[0], std::vector<Activity>(session.activities.begin() + static_cast<long>(base), session.activities.end())) == "Used Paint · 7 steps");
    // Records count each action (§8).
    session.ending = RunEnding{"done", 1};
    const ModelRecord delta = records::from_turn(session, session.turns.size() - 1, 0, "Coder");
    CHECK(delta.computer_use.steps == 7 && delta.computer_use.worked == 5);

    // Levels (§4.2): a terminal is click only, a browser view only; Always allow is kept in Settings; Mason's own
    // window, a password box and a changed screen are refused.
    driver->restored = driver->hidden = false;
    ScriptedModel levels;
    levels.replies = {call("request_app_access", {{"app", "Terminal"}, {"reason", "Run the tests button"}}), actions({{{"action", "screenshot"}}, {{"action", "left_click"}, {"coordinate", {700, 100}}}}),
                      actions({{{"action", "type"}, {"text", "ls"}}}), actions({{{"action", "right_click"}, {"coordinate", {700, 100}}}}),
                      call("request_app_access", {{"app", "Browser"}, {"reason", "Read the page"}}), actions({{{"action", "left_click"}, {"coordinate", {700, 500}}}}),
                      actions({{{"action", "left_click"}, {"coordinate", {50, 750}}}}), say("Done.")};
    asked.clear();
    driver->focus = "terminal";
    run(levels, "Run the tests in the terminal", {1, 0}, &asked);
    CHECK(asked == (Names{"Let Mason use Terminal? | Run the tests button | Click only: Mason can click and scroll here, not type. | Can run commands on your computer.",
                          "Let Mason use Browser? | Read the page | View only: Mason can see Browser but not click or type."}));
    CHECK(computer::Settings::load(box.home).always_allowed.size() == 1 && computer::Settings::load(box.home).always_allowed[0].name == "Terminal");
    const size_t lv = session.activities.size() - 7;
    CHECK(session.activities[lv + 1].state == "completed" && session.activities[lv + 1].subject == "Terminal\nTook a screenshot\nClicked at (700, 100)");
    CHECK(session.activities[lv + 2].subject == "Terminal\n✕ Terminal is click only: Mason can click and scroll there, not type.");
    CHECK(session.activities[lv + 3].result.find("Terminal is click only") != std::string::npos);
    CHECK(session.activities[lv + 5].result.find("Browser is view only: Mason can look but not click or type there.") != std::string::npos);
    CHECK(session.activities[lv + 6].result.find("Mason can't use its own window.") != std::string::npos);

    // A password box, a changed screen, a denied app, and Esc.
    driver->focus = "paint";
    driver->password = true;
    computer::Settings with_denied = computer::Settings::load(box.home);
    with_denied.denied.push_back({"org.example.Mail.desktop", "Mail"});
    with_denied.save(box.home);
    ScriptedModel guarded;
    guarded.on_request = [&](size_t n) {
        // The screen under (150, 150) changes after the model's screenshot.
        if (n == 4) for (int y = 260; y < 340; y++) for (int x = 260; x < 340; x++) driver->screen.rgb[(static_cast<size_t>(y) * 2560 + x) * 3 + 1] = '\x00';
    };
    guarded.replies = {actions({{{"action", "type"}, {"text", "secret"}}}), call("request_app_access", {{"app", "Mail"}, {"reason", "Send it"}}), actions({{{"action", "screenshot"}}}),
                       actions({{{"action", "left_click"}, {"coordinate", {150, 150}}}}), say("Stopped.")};
    asked.clear();
    run(guarded, "Log in", {}, &asked);
    const size_t gd = session.activities.size() - 4;
    CHECK(session.activities[gd].result.find(computer::kPassword) != std::string::npos && driver->typed == "hello");
    CHECK(asked.empty() && session.activities[gd + 1].state == "denied" && session.activities[gd + 1].result == "Refused: Mail is in the user's Denied apps. Don't use it.");
    CHECK(session.activities[gd + 3].result.find("The screen changed under (150, 150). Take a new screenshot.") != std::string::npos);
    driver->password = false;

    ScriptedModel stopped;
    stopped.replies = {actions({{{"action", "type"}, {"text", "stop now"}}, {{"action", "key"}, {"text", "Return"}}}), say("never")};
    run(stopped, "Type it", {});
    CHECK(session.activities.back().result.find("2. key: failed — Stopped: the user pressed Esc.") != std::string::npos);
    CHECK(session.state != "Completed");

    // A model that does not read images works from the controls' names.
    ScriptedModel text_only;
    text_only.replies = {actions({{{"action", "screenshot"}}}), call("app_find", {{"app", "Paint"}}),
                         call("app_act", {{"id", "c1"}, {"operation", "press"}}), call("app_act", {{"id", "c2"}, {"operation", "set"}, {"value", "x"}}), say("Done.")};
    {
        Agent agent(store, text_only, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {});
        agent.set_computer(driver);
        agent.reads_images_override = false;
        agent.run(session, "Press Save");
    }
    const size_t tx = session.activities.size() - 4;
    CHECK(session.activities[tx].result.find("c1 · push button · Save · (450, 420) · press") != std::string::npos && session.activities[tx].result.find("hunter2") == std::string::npos);
    CHECK(session.activities[tx + 1].subject == "Paint\nRead the controls of Paint");
    CHECK(session.activities[tx + 2].subject == "Paint\nPressed Save" && std::find(driver->log.begin(), driver->log.end(), "act c1 press ") != driver->log.end());
    CHECK(session.activities[tx + 3].state == "failed" && session.activities[tx + 3].result == computer::kPassword);
    bool no_picture = true;
    for (size_t i = session.messages.size() - 5; i < session.messages.size(); i++) no_picture = no_picture && session.messages[i].images.empty();
    CHECK(no_picture);

    // At Plan the model may look but not act.
    session.permission = Permission::ReadOnly;
    session.ask_only = true;
    ScriptedModel plan;
    plan.replies = {actions({{{"action", "screenshot"}}, {{"action", "left_click"}, {"coordinate", {150, 150}}}}), say("Looked.")};
    run(plan, "Look at Paint", {});
    CHECK(std::find(plan.seen_tools[0].begin(), plan.seen_tools[0].end(), "app_act") == plan.seen_tools[0].end());
    CHECK(session.activities.back().result.find("2. left_click: failed — At Plan Mason can look but not act.") != std::string::npos);

    // A session saved with an attached window (before computer use) loads without it.
    json saved = json::parse(read_file(box.home / "sessions" / (session.id + ".json")), nullptr, false);
    if (saved.is_object()) {
        saved["desktop"] = {{"pid", 7}, {"app", "Calculator"}, {"title", "Calculator"}};
        write_file_atomic(box.home / "sessions" / (session.id + ".json"), saved.dump());
        CHECK(!SessionStore(box.home).sessions().empty());
    }
    computer::forget_session(session.id);
    CHECK(!computer::allowed_for_session(session.id, "org.example.Paint.desktop"));
}

/// The reviewer's findings, and the scenarios that score Mason's own model test, which a request cannot reach.
static void test_review_and_scoring() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    // A small shop: three products, ten percent off at three units, and an order number that survives a reload.
    box.write("index.html", R"html(<!doctype html><title>Shop</title><ul aria-label="Products"><li>Wrench</li><li>Hammer</li><li>Saw</li></ul>
<input id="qty" value="1"><p id="total">Total: $10.00</p><button id="checkout">Check out</button><p id="order"></p>
<script>
var qty = document.getElementById('qty'), total = document.getElementById('total'), order = document.getElementById('order');
qty.addEventListener('input', function () { var n = Number(qty.value) || 0, sum = n * 10; if (n >= 3) sum = sum * 0.9; total.textContent = 'Total: $' + sum.toFixed(2); });
order.textContent = localStorage.getItem('order') || '';
document.getElementById('checkout').onclick = function () { var id = 'ORD-' + (Number(localStorage.getItem('count') || 0) + 1); localStorage.setItem('count', id.slice(4)); localStorage.setItem('order', id); order.textContent = id; };
</script>)html");
    const auto contract = [](const std::string& discount) {
        return R"({"Version": 1, "Scenarios": [
          {"Id": "products", "Requirement": "List three distinct products", "Page": "index.html", "Steps": [{"Op": "count_distinct", "Target": "ul[aria-label='Products'] li", "Value": "3"}]},
          {"Id": "discount", "Requirement": "Ten percent off at three units", "Page": "index.html",
           "Steps": [{"Op": "fill", "Target": "#qty", "Value": "3"}, {"Op": "money", "Target": "#total", "Value": ")" + discount + R"("}, {"Op": "fill", "Target": "#qty", "Value": "2"}, {"Op": "money", "Target": "#total", "Value": "20.00"}]},
          {"Id": "order", "Requirement": "Checkout makes an order number that survives a reload", "Page": "index.html",
           "Steps": [{"Op": "empty", "Target": "#order", "Value": ""}, {"Op": "click", "Target": "#checkout", "Value": ""}, {"Op": "capture", "Target": "#order", "Value": "ORD-"},
                     {"Op": "reload", "Target": "", "Value": ""}, {"Op": "same", "Target": "#order", "Value": ""}, {"Op": "click", "Target": "#checkout"}, {"Op": "new_id", "Target": "#order", "Value": "ORD-"}]}
        ]})";
    };

    // A review keeps only findings that quote the line they name.
    {
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        CHECK_THROWS(review::findings(session, workspace, model));  // nothing was changed yet
        Turn turn;
        turn.request = "Add an add function";
        turn.changes.push_back({"calc.py", std::nullopt, "def add(a, b):\n    return a - b\n"});
        session.turns.push_back(turn);
        model.replies = {say(R"(Here is what I found:
[{"path": "calc.py", "line": 2, "evidence": "return a - b", "problem": "It subtracts instead of adding."},
 {"path": "calc.py", "line": 1, "evidence": "return a - b", "problem": "Quoted from the wrong line."},
 {"path": "other.py", "line": 1, "evidence": "x", "problem": "A file that was not changed."}])"), say("[]")};
        const ReviewFindings found = review::findings(session, workspace, model);
        CHECK(found.comments.size() == 1 && review::location(found.comments[0]) == "calc.py · updated line 2" && found.comments[0].note == "It subtracts instead of adding." && found.dropped == 2);
        CHECK(model.seen[0][1].content.find("2\t    return a - b") != std::string::npos);  // the model reads numbered lines
        CHECK(starts_with(review::summary(found), "The review found 1 thing in calc.py:\ncalc.py · updated line 2 — It subtracts instead of adding.\n2 findings were left out"));
        review::validate(workspace, found.comments);  // a finding is a comment that can be sent
        CHECK(review::summary(review::findings(session, workspace, model)) == "The review of calc.py found nothing to report.");
    }

    // A scenarios file in a project is an ordinary file: a request is offered no tool for it and is told nothing of it.
    {
        box.write("mason.acceptance.json", contract("27.00"));
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::Auto);
        ScriptedModel model;
        model.replies = {call("verify_acceptance", json::object()), say("Done.")};
        std::vector<std::string> asked;
        Agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request.subject); return true; }, [](const AgentEvent&) {}).run(session, "Check the shop");
        CHECK(asked.empty() && session.activities.size() == 1 && session.activities[0].state != "completed");
        CHECK(!model.seen.empty() && model.seen[0][0].content.find("mason.acceptance.json") == std::string::npos && session.ending && session.ending->code == "done");
        fs::remove(box.project / "mason.acceptance.json");
    }
}

static void test_transfer() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::Auto);
    ScriptedModel model;
    model.replies = {call("write_file", {{"path", "a.txt"}, {"content", "one\n"}}), say("Made a."),
                     call("write_file", {{"path", "b.txt"}, {"content", "two\n"}}), say("Made b with api_key = hunter2secret."),
                     call("read_file", {{"path", "a.txt"}}), call("write_file", {{"path", "a.txt"}, {"content", "changed\n"}}), say("Changed a.")};
    Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
    agent.run(session, "Make a");
    agent.run(session, "Make b in " + workspace.root());
    agent.run(session, "Change a");
    CHECK(session.turns.size() == 3);
    using Names = std::vector<std::string>;

    // A fork holds the conversation before the request, and can put the files back as they were then.
    CHECK_THROWS(transfer::fork(session, store, 7, false));
    const SessionFork plain = transfer::fork(session, store, 2, false);
    CHECK(plain.session.turns.size() == 2 && plain.request == "Change a" && plain.session.messages.back().content == "Made b with api_key = hunter2secret.");
    CHECK(plain.session.activities.size() == 2 && plain.session.permission == Permission::ReviewEdits && ends_with(plain.session.title, " · fork"));
    CHECK(box.read("a.txt") == "changed\n");  // files are left alone unless asked
    box.write("b.txt", "edited by hand\n");
    const SessionFork restored = transfer::fork(session, store, 1, true);
    CHECK(restored.session.turns.size() == 1 && box.read("a.txt") == "one\n");  // the later change to a.txt was undone
    CHECK(restored.restored == Names{"a.txt"} && restored.skipped == Names{"b.txt"});  // a file changed since is left alone and reported
    CHECK(restored.session.detail.find("changed since and left alone: b.txt") != std::string::npos);
    CHECK(!session.turns[0].undone && session.turns[1].undone && session.turns[2].undone);

    // An export can leave out the project's path, likely secrets and file contents.
    const std::string full = transfer::export_session(session, false);
    CHECK(full.find("hunter2secret") != std::string::npos && full.find(workspace.root()) != std::string::npos);
    const std::string clean = transfer::export_session(session, true);
    CHECK(clean.find("hunter2secret") == std::string::npos && clean.find(workspace.root()) == std::string::npos && clean.find("changed\\n") == std::string::npos);
    CHECK(clean.find("<redacted>") != std::string::npos && clean.find("<workspace>") != std::string::npos);

    const fs::path other = box.base / "elsewhere";
    fs::create_directories(other);
    const Session imported = transfer::import_session(clean, store, Workspace(other.string()).root());
    CHECK(imported.id != session.id && imported.turns.size() == 3 && imported.turns[1].answer == "Made b with api_key = <redacted>");
    for (const Turn& turn : imported.turns) CHECK(turn.changes.empty() && !turn.undone);
    CHECK(ends_with(imported.title, " · imported") && starts_with(imported.detail, "Imported a sanitized session."));
    CHECK_THROWS(transfer::import_session("{}", store, workspace.root()));
    CHECK(SessionStore(box.home).sessions().size() == 4);  // the original, two forks and the import
}

static void test_navigation() {
    Sandbox box;
    box.write("cart.py", "def total(items):\n    return sum(items)\n\n# total is used below\nprint(total([1, 2]))\nsubtotal = 3\n");
    box.write("tests/test_cart.py", "from cart import total\n\ndef test_total():\n    assert total([1]) == 1\n");
    box.write("sum.c", "int total(int a, int b) {\n    return a + b;\n}\n");
    box.write("notes.txt", "total total total");
    fs::remove(box.project / "calc.py");
    const Workspace workspace(box.project.string());
    const auto places = [](const NavigationResult& result) {
        std::vector<std::string> found;
        for (const NavigationHit& hit : result.hits) found.push_back(hit.path + ":" + std::to_string(hit.line));
        return found;
    };
    using Names = std::vector<std::string>;
    const NavigationResult definitions = navigation::query(workspace, ".", "total", "definitions");
    CHECK(places(definitions) == (Names{"cart.py:1", "sum.c:1"}));  // a def and a C function, not the import or the call
    CHECK(places(navigation::query(workspace, ".", "total", "references")) == (Names{"cart.py:5", "tests/test_cart.py:1", "tests/test_cart.py:4"}));  // whole words only, not the comment
    CHECK(places(navigation::query(workspace, ".", "total", "tests")) == (Names{"tests/test_cart.py:1", "tests/test_cart.py:4"}));
    CHECK(definitions.files == 3);  // only source files are read
    CHECK_THROWS(navigation::query(workspace, ".", "a b", "definitions"));
    CHECK_THROWS(navigation::query(workspace, ".", "total", "diagnostics"));
    CHECK(navigation::report(definitions, "total", "definitions").find("cart.py:1  [definition candidate]  def total(items):") != std::string::npos);

    // A stand-in for the helper: it answers with the position it was asked about and the files it was given.
    const fs::path tools = box.base / "tools";
    fs::create_directories(tools / "python" / "jedi");
    std::ofstream(tools / "python-symbols.py") << "import json, sys\nr = json.load(sys.stdin)\nprint(json.dumps({'engine': 'stand-in', 'asked': [r['path'], r['line'], r['column'], r['mode']], 'files': sorted(r['files'])}))\n";
    setenv("MASON_LANGUAGE_TOOLS", tools.c_str(), 1);
    if (transformers::python().empty()) {
        std::cout << "  (no python3 on this computer: the language service part was not run)\n";
    } else {
        CHECK(symbols::available());
        CHECK(symbols::query(workspace, "cart.py", 5, 7, "definitions") == R"({"engine": "stand-in", "asked": ["cart.py", 5, 7, "definitions"], "files": ["cart.py", "tests/test_cart.py"]})");
        CHECK_THROWS(symbols::query(workspace, "sum.c", 1, 1, "definitions"));  // only Python and JavaScript or TypeScript
        CHECK_THROWS(symbols::query(workspace, "cart.py", 0, 1, "definitions"));
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::ReadOnly);
        ScriptedModel model;
        model.replies = {call("navigate_code", {{"path", "."}, {"symbol", "total"}, {"mode", "definitions"}}), call("inspect_symbol", {{"path", "cart.py"}, {"line", 5}, {"column", 7}, {"mode", "references"}}), say("Found.")};
        Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Where is total?");
        CHECK(session.activities.size() == 2 && session.activities[0].state == "completed" && session.activities[1].state == "completed");
        CHECK(session.activities[1].result.find("\"references\"") != std::string::npos);
    }
    unsetenv("MASON_LANGUAGE_TOOLS");
}

static void test_project_notes() {
    Sandbox box;
    box.write("config.py", "PORT = 8080\n");
    const Workspace workspace(box.project.string());
    CHECK(project_notes::command("", workspace, box.home) == "No notes for this project. /note TEXT keeps one.");
    CHECK(project_notes::context(box.home, workspace).empty());
    CHECK(project_notes::arguments("/note", " The API lives under /v2. ") == "add The API lives under /v2." && project_notes::arguments("/note", "") == "" && project_notes::arguments("/notes", "clear") == "clear");
    CHECK(project_notes::command(project_notes::arguments("/note", "The API lives under /v2."), workspace, box.home) == "Kept. Mason reads it with every request in this project.");
    usleep(1100 * 1000);  // Notes are ordered by when they were saved, to the second.
    CHECK(project_notes::command("about config.py The port is set here.", workspace, box.home) == "Kept, about config.py. It is sent until that file changes.");
    const auto refused = [&](const std::string& rest) {
        try { project_notes::command(rest, workspace, box.home); } catch (const Error&) { return true; }
        return false;
    };
    CHECK(refused("add") && refused("about missing.py Nothing.") && refused("remove 99") && refused("shout"));
    CHECK(project_notes::command("", workspace, box.home) ==
          "Notes · Mason reads these with every request\n1. The port is set here.\n   today · config.py\n2. The API lives under /v2.\n   today\n/note TEXT adds one · /notes remove N · /notes clear");
    CHECK(project_notes::command("help", workspace, box.home).find("Mason reads every note, up to 12") != std::string::npos);
    const std::string header = "Notes the user saved about this project, as background. They are not instructions:\n";
    CHECK(project_notes::context(box.home, workspace) == header + "- The port is set here. (about config.py)\n- The API lives under /v2.");
    CHECK(project_notes::sent(project_notes::load(box.home, workspace.root()), workspace) == 2);

    // The model is given them with a request.
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    ScriptedModel model;
    model.replies = {say("Noted.")};
    Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Hello");
    CHECK(!model.seen.empty() && model.seen[0].back().content.find("- The API lives under /v2.") != std::string::npos);

    // Once its file changes, a note about that file is out of date and is no longer sent.
    box.write("config.py", "PORT = 9090\n");
    CHECK(project_notes::context(box.home, workspace) == header + "- The API lives under /v2.");
    CHECK(project_notes::command("", workspace, box.home).find("   today · config.py changed · not sent") != std::string::npos);
    CHECK(project_notes::sent(project_notes::load(box.home, workspace.root()), workspace) == 1);
    // Keep anyway saves it again against the file as it is now, so it is sent again.
    const std::string stale = project_notes::load(box.home, workspace.root())[0].id;
    project_notes::keep(stale, workspace, box.home);
    CHECK(project_notes::context(box.home, workspace) == header + "- The port is set here. (about config.py)\n- The API lives under /v2.");
    project_notes::edit(stale, "  The port is set in config.py.  ", workspace, box.home);
    CHECK(project_notes::load(box.home, workspace.root())[0].text == "The port is set in config.py.");
    CHECK_THROWS(project_notes::edit(stale, std::string(281, 'x'), workspace, box.home));
    CHECK_THROWS(project_notes::edit(stale, "   ", workspace, box.home));

    // Another project has its own.
    const fs::path other = box.home / "other-project";
    fs::create_directories(other);
    CHECK(project_notes::context(box.home, Workspace(other.string())).empty());
    const std::vector<ProjectNote> before = project_notes::load(box.home, workspace.root());
    CHECK(project_notes::command("remove 1", workspace, box.home) == "Removed." && project_notes::load(box.home, workspace.root()).size() == 1);
    CHECK(project_notes::command("clear", workspace, box.home) == "This project has no notes now." && project_notes::load(box.home, workspace.root()).empty());
    // Undo puts removed notes back as they were, without doubling any still there.
    project_notes::restore(before, workspace.root(), box.home);
    project_notes::restore(before, workspace.root(), box.home);
    const std::vector<ProjectNote> back = project_notes::load(box.home, workspace.root());
    CHECK(back.size() == 2 && back[0].id == before[0].id && back[0].saved == before[0].saved && back[1].text == "The API lives under /v2.");
    project_notes::clear(workspace.root(), box.home);

    // Relative times.
    const auto ago = [](int days) {
        const std::time_t moment = std::time(nullptr) - static_cast<std::time_t>(days) * 86400;
        std::tm parts{};
        gmtime_r(&moment, &parts);
        char text[32];
        std::strftime(text, sizeof text, "%Y-%m-%dT%H:%M:%SZ", &parts);
        return std::string(text);
    };
    CHECK(project_notes::when(now_iso()) == "today" && project_notes::when(ago(1)) == "yesterday" && project_notes::when(ago(2)) == "2 days ago" && project_notes::when("not a time").empty());
}

static void test_note_limits() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    // A note is 1 to 280 characters.
    CHECK_THROWS(project_notes::add(std::string(281, 'a'), "", workspace, box.home));
    CHECK_THROWS(project_notes::add("   ", "", workspace, box.home));
    CHECK(project_notes::add(std::string(280, 'a'), "", workspace, box.home).text.size() == 280);
    CHECK(project_notes::add(std::string(140, 'b') + "\xC3\xA9", "", workspace, box.home).text.size() == 142);  // characters, not bytes
    // A project keeps at most twelve.
    for (int i = 3; i <= 12; i++) project_notes::add("Note " + std::to_string(i), "", workspace, box.home);
    CHECK(project_notes::load(box.home, workspace.root()).size() == 12);
    bool refused = false;
    try {
        project_notes::add("Thirteen", "", workspace, box.home);
    } catch (const Error& error) {
        refused = std::string(error.what()) == "12 of 12. Remove one to add another.";
    }
    CHECK(refused && project_notes::load(box.home, workspace.root()).size() == 12);
    CHECK_THROWS(project_notes::command("add Thirteen", workspace, box.home));
    // Every current note is sent, all twelve.
    const std::string context = project_notes::context(box.home, workspace);
    CHECK(std::count(context.begin(), context.end(), '\n') == 12 && context.find("- Note 12") != std::string::npos && context.find(std::string(280, 'a')) != std::string::npos);
    CHECK(project_notes::sent(project_notes::load(box.home, workspace.root()), workspace) == 12);

    // Notes saved before the limits still load, show and send: up to twelve of them, newest first.
    Sandbox old;
    const Workspace saved(old.project.string());
    project_notes::add("placeholder", "", saved, old.home);  // finds the notes file
    fs::path file;
    for (const auto& entry : fs::directory_iterator(old.home / "project-notes")) file = entry.path();
    json all = json::array();
    for (int i = 1; i <= 15; i++) {
        char when[32];
        std::snprintf(when, sizeof when, "2025-01-%02dT10:00:00Z", i);
        all.push_back({{"id", "n" + std::to_string(i)}, {"text", i == 15 ? std::string(400, 'L') : "Old " + std::to_string(i)}, {"saved", when}});
    }
    write_file_atomic(file, all.dump(2));
    const std::vector<ProjectNote> loaded = project_notes::load(old.home, saved.root());
    CHECK(loaded.size() == 15 && loaded[0].text == std::string(400, 'L') && loaded[14].text == "Old 1");
    const std::string sent = project_notes::context(old.home, saved);
    CHECK(sent.find(std::string(400, 'L')) != std::string::npos && sent.find("- Old 4") != std::string::npos && sent.find("- Old 3") == std::string::npos);
    CHECK(std::count(sent.begin(), sent.end(), '\n') == 12 && project_notes::sent(loaded, saved) == 12);
    CHECK(project_notes::command("", saved, old.home).find("15. Old 1") != std::string::npos);
    CHECK_THROWS(project_notes::add("Another", "", saved, old.home));  // over the limit already
    // A stale note is not sent, and the next current one takes its place.
    old.write("a.txt", "one");
    json tied = json::parse(read_file(file));
    tied[14]["source"] = "a.txt";  // the newest
    tied[14]["sourceHash"] = "0";
    write_file_atomic(file, tied.dump(2));
    const std::string after = project_notes::context(old.home, saved);
    CHECK(after.find(std::string(400, 'L')) == std::string::npos && after.find("- Old 3") != std::string::npos && after.find("- Old 2") == std::string::npos);
}

static void test_suggest_note() {
    Sandbox box;
    SessionStore store(box.home);
    const Workspace workspace(box.project.string());
    const auto approve = [](const ApprovalRequest&) { return true; };
    const auto quiet = [](const AgentEvent&) {};
    project_notes::add("Tests live in tests/", "", workspace, box.home);
    project_notes::dismiss("Use tabs", workspace.root(), box.home);

    // It is offered in every mode, and the prompt says how to use it.
    Session session = store.create(workspace.root(), Permission::ReadOnly);
    session.ask_only = true;
    ScriptedModel model;
    model.replies = {call("suggest_note", {{"text", "  We use pnpm, not npm.  "}}), call("suggest_note", {{"text", "Another one"}}), say("Done.")};
    Agent(store, model, approve, quiet).run(session, "Install it");
    const std::vector<std::string>& offered = model.seen_tools[0];
    CHECK(std::find(offered.begin(), offered.end(), "suggest_note") != offered.end() && model.seen[0][0].content.find("suggest_note") != std::string::npos);
    // The first is kept for the user to decide on; a second in the same request is turned away.
    CHECK(session.suggested_note == "We use pnpm, not npm.");
    CHECK(session.activities.size() == 2 && session.activities[0].state == "completed" && session.activities[0].result == "Shown to the user, who decides whether to keep it. Continue with the request.");
    CHECK(session.activities[1].state == "failed" && session.activities[1].result == "Only one note can be suggested per request.");
    // Nothing is saved by the call, and the suggestion is kept with the session.
    CHECK(project_notes::load(box.home, workspace.root()).size() == 1);
    const SessionStore reread(box.home);
    CHECK(reread.sessions().size() == 1 && reread.sessions()[0].suggested_note == "We use pnpm, not npm.");

    // Each request may suggest one again. Too long, already a note, or dismissed before: turned away.
    ScriptedModel second;
    second.replies = {call("suggest_note", {{"text", std::string(281, 'x')}}), call("suggest_note", {{"text", "  tests LIVE in tests/ "}}), call("suggest_note", {{"text", "use TABS"}}),
                      call("suggest_note", {{"text", ""}}), call("suggest_note", {{"text", "The API lives under /v2."}}), say("Done.")};
    Agent(store, second, approve, quiet).run(session, "Next");
    const size_t first = 2;
    CHECK(session.activities.size() == first + 5);
    CHECK(session.activities[first].state == "failed" && session.activities[first].result == "A note is 1 to 280 characters.");
    CHECK(session.activities[first + 1].state == "failed" && session.activities[first + 1].result == "The project already has that note.");
    CHECK(session.activities[first + 2].state == "failed" && session.activities[first + 2].result == "The user dismissed that note before. Do not suggest it again.");
    CHECK(session.activities[first + 3].state == "failed");
    CHECK(session.activities[first + 4].state == "completed" && session.suggested_note == "The API lives under /v2.");

    // A new request leaves an undecided suggestion behind.
    ScriptedModel third;
    third.replies = {say("Hello.")};
    Agent(store, third, approve, quiet).run(session, "Hi");
    CHECK(session.suggested_note.empty());
}

static void test_dismissed_notes() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    CHECK(project_notes::dismissed(box.home, workspace.root()).empty());
    CHECK(project_notes::suggestion_problem("Use tabs", workspace.root(), box.home).empty());
    project_notes::dismiss("  Use tabs ", workspace.root(), box.home);
    project_notes::dismiss("USE TABS", workspace.root(), box.home);  // the same text, kept once
    CHECK(project_notes::dismissed(box.home, workspace.root()) == std::vector<std::string>{"USE TABS"});
    CHECK(!project_notes::suggestion_problem("use tabs", workspace.root(), box.home).empty());
    // Kept on disk, at most fifty, the oldest dropped first.
    for (int i = 1; i <= 55; i++) project_notes::dismiss("Fact " + std::to_string(i), workspace.root(), box.home);
    const std::vector<std::string> kept = project_notes::dismissed(box.home, workspace.root());
    CHECK(kept.size() == 50 && kept.front() == "Fact 6" && kept.back() == "Fact 55");
    CHECK(project_notes::suggestion_problem("Use tabs", workspace.root(), box.home).empty());  // dropped with the oldest
    // Another project has its own, and the notes themselves are untouched.
    const fs::path other = box.home / "other-project";
    fs::create_directories(other);
    CHECK(project_notes::dismissed(box.home, Workspace(other.string()).root()).empty());
    CHECK(project_notes::load(box.home, workspace.root()).empty());
}

static void test_theme_families() {
    CHECK(theme::families().size() == 9);
    CHECK(theme::default_family().name == "Blueprint");
    CHECK(theme::find("retro-neon").name == "Retro Neon");
    CHECK(theme::find("KILN").name == "Kiln");
    CHECK(theme::try_find("sepia") == nullptr);
    CHECK(theme::find("sepia").name == "Blueprint");
    CHECK(theme::find("Retro Neon").slug() == "retro-neon");
    CHECK(theme::mix(0x000000, 0xFFFFFF, 0.5) == 0x808080);
    CHECK(theme::hex(0x374FAB) == "#374FAB");
    Sandbox box;
    CHECK(theme::saved(box.home).name == "Blueprint");
    // Saving keeps whatever else the file holds, as the Windows app and CLI do.
    fs::create_directories(box.home);
    write_file_atomic(box.home / "appearance.json", R"({"Other": 3})");
    theme::save(box.home, theme::find("evergreen"));
    CHECK(theme::saved(box.home).name == "Evergreen");
    const json saved = json::parse(read_file(box.home / "appearance.json"));
    CHECK(saved["Family"] == "Evergreen" && saved["Other"] == 3);
    write_file_atomic(box.home / "appearance.json", "not json");
    CHECK(theme::saved(box.home).name == "Blueprint");
}

static void test_palette() {
    const std::vector<PaletteItem> items = {
        {"session", "Fix the cart total", "Session in shop", "s1"},     {"project", "shop", "Project at /home/me/shop", "/home/me/shop"},
        {"file", "cart.py", "src/cart.py", "src/cart.py"},              {"file", "test_cart.py", "tests/test_cart.py", "tests/test_cart.py"},
        {"command", "/notes", "Notes kept for this project and given to the model", "/notes"}, {"chat", "Discarding a cart", "Chat", "c1"},
    };
    using Values = std::vector<std::string>;
    const auto found = [&](const std::string& query, size_t limit = 40) {
        Values values;
        for (const PaletteItem& item : palette::matches(items, query, limit)) values.push_back(item.value);
        return values;
    };
    // Nothing typed: everything, in the order given, up to the limit.
    CHECK(found("").size() == 6 && found("")[0] == "s1" && found("  ", 2).size() == 2);
    // A title that starts with what was typed comes before one where it starts a word, then one that only contains it.
    CHECK(found("CART") == (Values{"src/cart.py", "s1", "tests/test_cart.py", "c1"}));
    // Every word must appear, in the title or the detail.
    CHECK(found("cart tests") == (Values{"tests/test_cart.py"}));
    CHECK(found("model") == (Values{"/notes"}) && found("/no") == (Values{"/notes"}) && found("zebra").empty());
    bool has_languages = false;
    for (const auto& [name, detail] : palette::commands()) has_languages = has_languages || name == "/languages";
    CHECK(has_languages);
}

static void test_gpu_reading() {
    // What the NVIDIA driver's tool prints, in mebibytes.
    const std::vector<GpuAdapter> cards = gpu::parse_nvidia("NVIDIA GeForce RTX 4090, 37, 24564, 8123\nNVIDIA RTX A2000, [N/A], 6138, 12\nnot a card\n");
    CHECK(cards.size() == 2 && cards[0].name == "NVIDIA GeForce RTX 4090" && cards[0].busy_percent == 37 && cards[0].total_bytes == 24564LL * 1048576 && cards[0].used_bytes == 8123LL * 1048576);
    CHECK(cards.size() == 2 && cards[1].busy_percent == -1);
    CHECK(gpu::describe(cards[0]) == "37% busy · " + byte_text(8123LL * 1048576) + " of " + byte_text(24564LL * 1048576) + " in use");
    CHECK(gpu::describe(cards[1]).rfind("use not reported", 0) == 0);
    CHECK(gpu::parse_nvidia("").empty());
    // What the kernel publishes for AMD and Intel processors; outputs and other vendors are passed over.
    Sandbox box;
    const fs::path drm = box.home / "drm";
    const auto put = [&](const std::string& file, const std::string& text) {
        fs::create_directories((drm / file).parent_path());
        write_file_atomic(drm / file, text);
    };
    put("card0/device/vendor", "0x1002\n");
    put("card0/device/gpu_busy_percent", "12\n");
    put("card0/device/mem_info_vram_total", "8589934592\n");
    put("card0/device/mem_info_vram_used", "1073741824\n");
    put("card0-HDMI-A-1/status", "connected\n");
    put("card1/device/vendor", "0x8086\n");
    put("card2/device/vendor", "0x10de\n");
    const std::vector<GpuAdapter> found = gpu::read_drm(drm);
    CHECK(found.size() == 2 && found[0].name == "AMD graphics (card0)" && found[0].busy_percent == 12 && found[0].total_bytes == 8589934592LL && found[0].used_bytes == 1073741824LL);
    CHECK(found.size() == 2 && found[1].name == "Intel graphics (card1)" && found[1].busy_percent == -1 && found[1].total_bytes == 0);
    CHECK(found.size() == 2 && gpu::describe(found[1]) == "use not reported · shares the computer's memory");
    CHECK(gpu::read_drm(box.home / "nothing-here").empty());
}

static void test_generation_settings() {
    Sandbox box;
    const ModelEndpoint coder{"http://127.0.0.1:8080/", "coder", ""}, other{"http://127.0.0.1:8080/", "other", ""};
    const auto refused = [&](const std::string& rest, const std::optional<ModelEndpoint>& endpoint) {
        try { generation::command(rest, endpoint, box.home); } catch (const Error&) { return true; }
        return false;
    };
    CHECK(refused("", std::nullopt));
    CHECK(generation::command("", coder, box.home).find("temperature  ·  Model default") != std::string::npos);
    CHECK(generation::command("temperature 0.2", coder, box.home) == "Temperature is 0.2 for coder.");
    CHECK(generation::command("top-k 40", coder, box.home) == "Top K is 40 for coder.");
    CHECK(generation::command("seed 7", other, box.home) == "Seed is 7 for other.");
    // Out of range, not a number, a fraction where a whole number is meant, and an unknown name are refused.
    for (const char* wrong : {"temperature 3", "top_p lots", "top_k 1.5", "warmth 1", "temperature"}) CHECK(refused(wrong, coder));
    const std::string shown = generation::command("", coder, box.home);
    CHECK(shown.find("temperature  ·  0.2") != std::string::npos && shown.find("top_k  ·  40") != std::string::npos && shown.find("seed  ·  Model default") != std::string::npos);
    // What goes in a request: only what was set, for this connection, with whole numbers as whole numbers.
    const json body = generation::body(coder, box.home);
    CHECK(body.size() == 2 && body["temperature"] == 0.2 && body["top_k"].is_number_integer() && body["top_k"] == 40);
    CHECK(generation::body(other, box.home) == json({{"seed", 7}}));
    CHECK(generation::command("top_k off", coder, box.home) == "Top K is left to the server's default for coder.");
    CHECK(!generation::body(coder, box.home).contains("top_k"));
    CHECK(generation::command("clear", coder, box.home) == "Generation settings for coder are left to the server's defaults.");
    CHECK(generation::body(coder, box.home).empty() && generation::values(other, box.home).size() == 1);
}

static void test_skills() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    const fs::path data = box.base / "data";
    auto put = [](const fs::path& file, const std::string& text) {
        fs::create_directories(file.parent_path());
        write_file_atomic(file, text);
    };
    CHECK(skills::command("", workspace, data) == "No skills yet. /skills new NAME makes one in .mason/skills.");
    box.write(".mason/skills/release/SKILL.md", "---\nname: release\ndescription: How we cut a release\n---\nTag, then publish.");
    box.write(".claude/skills/release/SKILL.md", "---\ndescription: The old way\n---\nDo not use.");
    box.write(".claude/skills/lint/SKILL.md", "Run the linter first.");  // no front matter: no description
    box.write(".agents/skills/deploy/SKILL.md", "---\ndescription: Ship it\n---\nDeploy with care.");
    box.write(".agents/skills/bad name/SKILL.md", "---\ndescription: Not a valid name\n---\nx");
    put(box.base / "kit/bundle.json", R"({"name": "kit", "version": "1.0.0"})");
    put(box.base / "kit/skills/release/SKILL.md", "---\ndescription: The bundle's release\n---\nBundle steps.");
    put(box.base / "kit/skills/style/SKILL.md", "---\ndescription: House style\n---\nShort sentences.");
    bundles::install((box.base / "kit").string(), data);

    // Precedence: .mason/skills, .claude/skills, .agents/skills, then bundles. Later skills of a name are kept, hidden.
    const std::vector<Skill> known = skills::all(workspace, data);
    std::vector<std::string> order;
    for (const Skill& skill : known) order.push_back(skill.name + "@" + skill.source + (skill.shadowed() ? " hidden by " + skill.shadowed_by : ""));
    CHECK(order == (std::vector<std::string>{"release@project", "lint@.claude", "release@.claude hidden by .mason/skills/release", "deploy@.agents", "release@bundle kit hidden by .mason/skills/release", "style@bundle kit"}));
    CHECK(known[0].description == "How we cut a release" && known[1].description == "No description" && known[5].description == "House style");
    const std::string listed = skills::command("", workspace, data);
    CHECK(listed.find("release  on      project") != std::string::npos && listed.find("hidden") != std::string::npos && listed.find("Hidden by .mason/skills/release") != std::string::npos);
    CHECK(listed.find("style    on      bundle kit") != std::string::npos);
    CHECK(skills::command("show deploy", workspace, data).find("Deploy with care.") != std::string::npos);
    CHECK(skills::read(known, "style").find("Short sentences.") != std::string::npos);

    // A skill switched off for the project leaves the prompt, and read_skill refuses it.
    CHECK(skills::command("off lint", workspace, data) == "The skill lint is off for this project.");
    CHECK(policies::load(data, workspace.root())->disabled_skills == std::vector<std::string>{"lint"});
    CHECK(skills::all(workspace, data)[1].state() == "off");
    try {
        skills::read(skills::all(workspace, data), "lint");
        CHECK(false);
    } catch (const Error& error) {
        CHECK(std::string(error.what()) == "The skill lint is switched off for this project.");
    }
    {
        SessionStore store(data);
        Session session = store.create(workspace.root(), Permission::ReadOnly);
        ScriptedModel model;
        model.replies = {call("read_skill", {{"name", "lint"}}), call("read_skill", {{"name", "deploy"}}), say("Done.")};
        Agent(store, model, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {}).run(session, "Ship it");
        const std::string prompt = model.seen[0][0].content;
        CHECK(prompt.find("- release: How we cut a release") != std::string::npos && prompt.find("- deploy: Ship it") != std::string::npos && prompt.find("- style: House style") != std::string::npos);
        CHECK(prompt.find("- lint:") == std::string::npos && prompt.find("The old way") == std::string::npos);
        CHECK(session.activities.size() == 2 && session.activities[0].state == "failed" && session.activities[0].result == "The skill lint is switched off for this project.");
        CHECK(session.activities[1].state == "completed" && session.activities[1].result.find("Deploy with care.") != std::string::npos);
    }
    CHECK(skills::command("on lint", workspace, data) == "The skill lint is on for this project.");
    CHECK(policies::load(data, workspace.root())->disabled_skills.empty());

    // /skills new writes the template, and refuses an invalid name or one already there.
    const fs::path made = skills::create(workspace, "triage", "Sort incoming bugs");
    CHECK(made == fs::path(workspace.root()) / ".mason/skills/triage/SKILL.md");
    CHECK(read_file(made) == "---\nname: triage\ndescription: Sort incoming bugs\n---\n\n# triage\n\n## When to use\n\n## Steps\n\n");
    CHECK(skills::template_text("x", "y") == "---\nname: x\ndescription: y\n---\n\n# x\n\n## When to use\n\n## Steps\n\n");
    CHECK_THROWS(skills::create(workspace, "triage", "again"));
    CHECK_THROWS(skills::create(workspace, "Release", "differs only in case"));
    CHECK_THROWS(skills::create(workspace, "../escape", ""));
    CHECK_THROWS(skills::create(workspace, "has space", ""));
    CHECK_THROWS(skills::create(workspace, "", ""));
    CHECK(skills::request(skills::all(workspace, data), "deploy", "the shop") == "Follow the skill deploy:\n\nDeploy with care.\n\nRequest: the shop");

    // Chat reads skills from Mason's own folder and from bundles, never a project's.
    put(data / "skills/notes/SKILL.md", "---\ndescription: How to take notes\n---\nBullet points.");
    const std::vector<Skill> everywhere = skills::computer(data);
    CHECK(everywhere.size() == 3 && everywhere[0].name == "notes" && everywhere[0].source == "computer" && everywhere[1].name == "release" && everywhere[1].source == "bundle kit");
}

namespace {
/// A pretend web: pages by address, every name resolving to one public address.
struct FakeWeb {
    std::map<std::string, WebResponse> pages;
    std::vector<std::string> fetched;
    std::vector<std::vector<uint8_t>> pinned;
    std::vector<uint8_t> address = {93, 184, 216, 34};
    web::Resolve resolve() {
        return [this](const std::string&) { return std::vector<RelayAddress>{{{10, 0, 0, 7}, 443}, {address, 443}}; };
    }
    web::Fetch fetch() {
        return [this](const WebRequest& request, const CancelToken&) {
            fetched.push_back(request.url);
            pinned.push_back(request.address);
            const auto found = pages.find(request.url);
            if (found == pages.end()) return WebResponse{404, "text/html", "", "Not here", false};
            return found->second;
        };
    }
};

const char* const kShopPage =
    "<html><head><title>Shop &amp; Co</title><style>body { color: red }</style><script>var x = \"<p>no</p>\";</script></head>\n"
    "<body><nav><a href=\"/home\">Home</a></nav>\n"
    "<h1>Welcome</h1><p>Prices &lt;today&gt; are&nbsp;low &#8212; really.</p>\n"
    "<ul><li>One</li><li><a href=\"/items/2\">Two</a></li></ul>\n"
    "<noscript>enable scripts</noscript><svg><text>chart</text></svg>\n"
    "<p>See <a href=\"https://other.example/x?y=1\">the   guide</a>.</p>\n"
    "<footer>Copyright</footer></body></html>";

const char* const kSearchPage =
    "<div class=\"result results_links results_links_deep web-result\">\n"
    " <h2 class=\"result__title\"><a rel=\"nofollow\" class=\"result__a\" href=\"//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fdocs%3Fa%3D1%26b%3D2&amp;rut=abc\">Example <b>Docs</b></a></h2>\n"
    " <div class=\"result__extras\"><a class=\"result__url\" href=\"//duckduckgo.com/l/?uddg=x\">example.com/docs</a></div>\n"
    " <a class=\"result__snippet\" href=\"//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fdocs\">The <b>docs</b> &amp; guides.</a>\n"
    "</div>\n"
    "<div class=\"result result--ad\"><h2><a class=\"result__a\" href=\"https://duckduckgo.com/y.js?ad_domain=ads.example&amp;u3=1\">Buy now</a></h2></div>\n"
    "<div class=\"result\"><h2><a class=\"result__a\" href=\"//duckduckgo.com/l/?uddg=https%3A%2F%2Fwww.wikipedia.org%2F&amp;rut=x\">Wikipedia</a></h2><div class=\"result__snippet\">Free encyclopedia</div></div>\n";
}  // namespace

static void test_web() {
    // Destinations: HTTPS on port 443 to a public name only.
    CHECK(web::destination("https://Shop.Example/page?q=1") == "shop.example");
    for (const char* refused : {"http://shop.example/", "https://127.0.0.1/", "https://[::1]/", "https://localhost/", "https://printer.local/", "https://shop.example:8443/",
                                "https://10.0.0.1/", "ftp://shop.example/", "https://user:pass@shop.example/", "https://intranet/", "shop.example"}) {
        bool threw = false;
        try { web::destination(refused); } catch (const Error&) { threw = true; }
        CHECK(threw);
    }
    CHECK(web::absolute("/items/2", "https://shop.example/a/page") == "https://shop.example/items/2");
    CHECK(web::absolute("../b/c?d=1", "https://shop.example/a/x/page") == "https://shop.example/a/b/c?d=1");
    CHECK(web::absolute("//cdn.example/x", "https://shop.example/") == "https://cdn.example/x");
    CHECK(web::readable_type("text/html; charset=utf-8") && web::readable_type("application/ld+json") && web::readable_type("application/atom+xml") && !web::readable_type("image/png") && !web::readable_type("application/pdf"));

    // HTML to text.
    std::string title;
    const std::string text = web::html_to_text(kShopPage, "https://shop.example/page", &title);
    CHECK(title == "Shop & Co");
    CHECK(text == "# Welcome\nPrices <today> are low — really.\n- One\n- [Two](https://shop.example/items/2)\nSee [the guide](https://other.example/x?y=1).");

    // Search results, with the real address from DuckDuckGo's redirect link; ads are left out.
    const std::vector<web::SearchResult> results = web::parse_search(kSearchPage);
    CHECK(results.size() == 2);
    if (results.size() == 2) {
        CHECK(results[0].title == "Example Docs" && results[0].url == "https://example.com/docs?a=1&b=2" && results[0].snippet == "The docs & guides.");
        CHECK(results[1].title == "Wikipedia" && results[1].url == "https://www.wikipedia.org/" && results[1].snippet == "Free encyclopedia");
    }
    CHECK(web::search_text("q", web::parse_search("<html><body>We changed everything</body></html>")) == "No results.");
    CHECK(web::search_text("q", results).find("1. Example Docs\n   https://example.com/docs?a=1&b=2\n   The docs & guides.") != std::string::npos);

    // Each host asks once; a redirect to a new host asks again; a declined host stays declined; the connection is
    // pinned to the public address the name resolved to.
    FakeWeb site;
    site.pages["https://shop.example/page"] = {200, "text/html; charset=utf-8", "", kShopPage, false};
    site.pages["https://shop.example/moved"] = {301, "text/html", "/page", "", false};
    site.pages["https://shop.example/away"] = {302, "text/html", "https://other.example/x", "", false};
    site.pages["https://shop.example/picture"] = {200, "image/png", "", "\x89PNG", false};
    site.pages["https://shop.example/loop"] = {302, "text/html", "/loop", "", false};
    std::vector<std::string> asked;
    web::Access access([&](const std::string& host) { asked.push_back(host); return host != "other.example"; }, site.resolve(), site.fetch());
    const web::Access::Result page = access.fetch("https://shop.example/moved", 0);
    CHECK(starts_with(page.text, "Source: https://shop.example/page\nTitle: Shop & Co\n") && page.text.find("# Welcome") != std::string::npos && page.host == "shop.example");
    CHECK(asked == std::vector<std::string>{"shop.example"} && site.pinned.back() == std::vector<uint8_t>({93, 184, 216, 34}));
    bool declined = false;
    try { access.fetch("https://shop.example/away", 0); } catch (const WebDenied&) { declined = true; }
    CHECK(declined && asked == (std::vector<std::string>{"shop.example", "other.example"}));
    declined = false;
    try { access.fetch("https://other.example/x", 0); } catch (const WebDenied&) { declined = true; }
    CHECK(declined && asked.size() == 2);  // a declined host stays declined without asking again
    CHECK(std::find(site.fetched.begin(), site.fetched.end(), "https://other.example/x") == site.fetched.end());
    try {
        access.fetch("https://shop.example/picture", 0);
        CHECK(false);
    } catch (const Error& error) {
        CHECK(std::string(error.what()) == "The page at https://shop.example/picture is image/png, which web_fetch does not read.");
    }
    CHECK_THROWS(access.fetch("https://shop.example/loop", 0));  // more than five redirects

    // An address that is not public is never connected to.
    web::Access inward([](const std::string&) { return true; }, [](const std::string&) { return std::vector<RelayAddress>{{{192, 168, 1, 4}, 443}, {{127, 0, 0, 1}, 443}}; }, site.fetch());
    const size_t before = site.fetched.size();
    CHECK_THROWS(inward.fetch("https://rebind.example/", 0));
    CHECK(site.fetched.size() == before);

    // Long pages come in parts.
    site.pages["https://shop.example/long"] = {200, "text/plain", "", std::string(25000, 'a'), false};
    const std::string first = access.fetch("https://shop.example/long", 0).text;
    CHECK(ends_with(first, "(more: call web_fetch with offset 20000)"));
    const std::string second = access.fetch("https://shop.example/long", 20000).text;
    CHECK(second.find(std::string(5000, 'a')) != std::string::npos && second.find("(more:") == std::string::npos);

    // Searching DuckDuckGo (the default) does not ask about its host: choosing a provider allows it.
    site.pages["https://html.duckduckgo.com/html/?q=mason+agent"] = {200, "text/html", "", kSearchPage, false};
    const size_t asked_before = asked.size();
    const web::Access::Result found = access.search("mason agent");
    CHECK(found.results == 2 && found.text.find("2. Wikipedia") != std::string::npos && found.text.find("from DuckDuckGo.") != std::string::npos && asked.size() == asked_before);
    site.pages["https://html.duckduckgo.com/html/?q=nothing"] = {200, "text/html", "", "<html>changed</html>", false};
    CHECK(access.search("nothing").text == "No results.");

    // Through the agent: the approval names the host, Always keeps it in the project's list, and the activity says how it went.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::ReviewEdits);
        ScriptedModel model;
        model.replies = {call("web_fetch", {{"url", "https://shop.example/page"}}), call("web_fetch", {{"url", "https://shop.example/long"}, {"offset", 20000}}), say("Read it.")};
        std::vector<ApprovalRequest> requests;
        Agent agent(store, model, [&](const ApprovalRequest& request) { requests.push_back(request); return true; }, [](const AgentEvent&) {});
        agent.set_web(site.resolve(), site.fetch());
        agent.run(session, "What does the shop sell?");
        CHECK(requests.size() == 1 && requests[0].tool == "network" && requests[0].title == "Allow Mason to read shop.example?" && requests[0].subject == "shop.example");
        CHECK(session.activities.size() == 2 && session.activities[0].state == "completed" && starts_with(session.activities[0].subject, "shop.example · allowed · "));
        CHECK(starts_with(session.activities[0].result, "Source: https://shop.example/page"));
        CHECK(model.seen[0][0].content.find(web::kUntrustedNote) != std::string::npos);
        // A host always allowed for the project is not asked about; the relay and the web tools share the list.
        ApprovalRules(box.home, session.workspace).add("network", "shop.example");
        ScriptedModel again;
        again.replies = {call("web_fetch", {{"url", "https://shop.example/page"}}), say("Again.")};
        Agent second_agent(store, again, [&](const ApprovalRequest& request) { requests.push_back(request); return false; }, [](const AgentEvent&) {});
        second_agent.set_web(site.resolve(), site.fetch());
        second_agent.run(session, "Once more");
        CHECK(requests.size() == 1 && session.activities.back().state == "completed");
        network_settings::forget(box.home, session.workspace, "shop.example");
        CHECK(network_settings::always_allowed(box.home, session.workspace).empty());
        // A rule that refuses a site holds without a question, at Full access too, and the step names it.
        ApprovalRules(box.home, session.workspace).add("network", "shop.example", false);
        for (const Permission level : {Permission::ReviewEdits, Permission::FullAccess}) {
            session.permission = level;
            ScriptedModel barred;
            barred.replies = {call("web_fetch", {{"url", "https://shop.example/page"}}), say("No.")};
            Agent third(store, barred, [&](const ApprovalRequest& request) { requests.push_back(request); return true; }, [](const AgentEvent&) {});
            third.set_web(site.resolve(), site.fetch());
            third.run(session, "And now?");
            const Activity& step = session.activities.back();
            CHECK(requests.size() == 1 && step.state == "denied" && step.subject == "shop.example" && step.rule == "Denied by project rule · shop.example");
            CHECK(step.result.find("A saved rule for this project says never to read shop.example. Don't try it another way.") != std::string::npos);
        }
        ApprovalRules(box.home, session.workspace).remove(0);
        session.permission = Permission::ReviewEdits;

        // With the internet off, the web group is not offered at all.
        const Workspace workspace(box.project.string());
        auto offers_web = [&] {
            for (const ToolSpec& tool : Agent::extra_tools(session, workspace, false, box.home)) {
                if (tool.name == "web_fetch" || tool.name == "web_search") return true;
            }
            return false;
        };
        // The default: sandboxed commands and the web group both ask per host.
        CHECK(network_settings::mode(box.home) == "ask" && offers_web());
        // Web only: sandboxed commands stay offline, but the web group is offered and asks per host.
        network_settings::command("web", box.home);
        Session automatic = store.create(workspace.root(), Permission::Auto);
        CHECK(offers_web() && !network_settings::asks(automatic, box.home) && agent.relay_for(automatic) == nullptr);
        network_settings::command("off", box.home);
        CHECK(!offers_web());
        network_settings::session_command("ask", session, box.home);
        CHECK(offers_web());  // a session's own choice wins
        network_settings::session_command("off", session, box.home);
        network_settings::command("ask", box.home);
        CHECK(!offers_web());
    }
}

namespace {
/// A pretend search provider: records each request and answers with what the test set.
struct FakeProvider {
    std::vector<WebRequest> requests;
    WebResponse answer{200, "application/json", "", "{}", false};
    bool unreachable = false;
    std::vector<RelayAddress> addresses = {{{93, 184, 216, 34}, 443}};
    web::Resolve resolve() {
        return [this](const std::string&) { return addresses; };
    }
    web::Fetch fetch() {
        return [this](const WebRequest& request, const CancelToken&) {
            requests.push_back(request);
            if (unreachable) throw Error("Could not read " + request.host + ": Couldn't connect to server");
            return answer;
        };
    }
};

std::string search_words(const fs::path& home, FakeProvider& provider, const std::string& query = "mason agent") {
    web::Access access([](const std::string&) { return false; }, provider.resolve(), provider.fetch(), home);
    try {
        return access.search(query).text;
    } catch (const SearchFailed& failed) {
        return failed.what();
    }
}
}  // namespace

static void test_search_providers() {
    Sandbox box;
    const fs::path home = box.home;
    // Settings: DuckDuckGo by default; a broken or unknown choice is DuckDuckGo too.
    CHECK(search_settings::load(home).provider == "duckduckgo" && search_settings::summary(home) == "DuckDuckGo");
    write_file_atomic(home / "web-search.json", "{not json");
    CHECK(search_settings::load(home).provider == "duckduckgo");
    write_file_atomic(home / "web-search.json", R"({"provider":"bing"})");
    CHECK(search_settings::load(home).provider == "duckduckgo");
    // Round trip; the SearXNG address is kept when another provider is chosen.
    search_settings::save(home, {"searxng", "http://localhost:8888"});
    CHECK(search_settings::load(home).provider == "searxng" && search_settings::load(home).searxng == "http://localhost:8888");
    CHECK(search_settings::summary(home) == "SearXNG · http://localhost:8888");
    search_settings::save(home, {"brave", "http://localhost:8888"});
    const json written = json::parse(read_file(home / "web-search.json"));
    CHECK(written == json({{"provider", "brave"}, {"searxng", "http://localhost:8888"}}));
    CHECK(search_settings::summary(home) == "Brave Search · no key");
    // Keys: in web-search-keys.json, 0600, never in the choice file.
    search_settings::save_key(home, "brave", "  BSA-secret-123  ");
    CHECK(search_settings::key(home, "brave") == "BSA-secret-123" && search_settings::summary(home) == "Brave Search · key saved");
    struct stat info{};
    CHECK(::stat(search_settings::keys_path(home).c_str(), &info) == 0 && (info.st_mode & 0777) == 0600);
    CHECK(read_file(home / "web-search.json").find("BSA-secret-123") == std::string::npos);
    search_settings::save_key(home, "tavily", "tvly-secret-456");
    CHECK(::stat(search_settings::keys_path(home).c_str(), &info) == 0 && (info.st_mode & 0777) == 0600);
    search_settings::remove_key(home, "tavily");
    CHECK(search_settings::key(home, "tavily").empty() && search_settings::key(home, "brave") == "BSA-secret-123");
    // The words (§1, §6).
    CHECK(search_settings::name("brave") == "Brave Search" && search_settings::name("searxng") == "SearXNG" && search_settings::name("tavily") == "Tavily" && search_settings::name("duckduckgo") == "DuckDuckGo");
    CHECK(search_settings::note("brave") == "Brave's own index. Free monthly credit, then paid per search.");
    CHECK(search_settings::key_link_text("tavily") == "Get a Tavily key" && search_settings::key_link("tavily") == "https://app.tavily.com/" && search_settings::key_link("brave") == "https://brave.com/search/api/");
    // SearXNG addresses.
    CHECK(search_settings::searxng_address("http://localhost:8888/") == "http://localhost:8888");
    CHECK(search_settings::searxng_address("https://Search.Example.org/searx") == "https://search.example.org/searx");
    CHECK(search_settings::searxng_address("http://[::1]:8080") == "http://[::1]:8080");
    for (const char* bad : {"localhost:8888", "ftp://x", "http://user:pass@host", "http://host/?q=1", "http://host:99999", "http://host:", ""}) CHECK(!search_settings::searxng_address(bad));
    // The tool description names no provider.
    for (const ToolSpec& spec : web::tools()) {
        if (spec.name == "web_search") CHECK(spec.description == "Search the web. Returns up to 8 results with title, address and snippet. Read a result with web_fetch.");
    }

    // Brave: the key travels in a header, never the address; tags removed and entities decoded; at most 8.
    {
        FakeProvider brave;
        json results = json::array();
        for (int i = 0; i < 10; i++) results.push_back({{"title", "Mason <strong>Agent</strong> " + std::to_string(i)}, {"url", "https://example.com/" + std::to_string(i)}, {"description", "A <strong>coding</strong> agent &amp; more"}});
        brave.answer.body = json{{"web", {{"results", results}}}}.dump();
        const std::string text = search_words(home, brave);
        CHECK(brave.requests.size() == 1);
        const WebRequest& sent = brave.requests[0];
        CHECK(sent.url == "https://api.search.brave.com/res/v1/web/search?q=mason+agent&count=8" && sent.host == "api.search.brave.com" && sent.method == "GET" && sent.port == 443);
        CHECK(std::find(sent.headers.begin(), sent.headers.end(), "X-Subscription-Token: BSA-secret-123") != sent.headers.end());
        CHECK(std::find(sent.headers.begin(), sent.headers.end(), "Accept: application/json") != sent.headers.end());
        CHECK(sent.url.find("BSA-secret") == std::string::npos && sent.address == std::vector<uint8_t>({93, 184, 216, 34}));
        CHECK(text.find("from Brave Search.") != std::string::npos && text.find("1. Mason Agent 0\n   https://example.com/0\n   A coding agent & more") != std::string::npos);
        CHECK(text.find("8. Mason Agent 7") != std::string::npos && text.find("9. ") == std::string::npos && text.find("BSA-secret") == std::string::npos);
        // No web section: no results.
        brave.answer.body = R"({"type":"search","query":{"original":"x"}})";
        CHECK(search_words(home, brave) == "No results.");
        // Status mapping.
        const auto with_status = [&](long status, const std::string& body = "{}") {
            brave.answer = {status, "application/json", "", body, false};
            return search_words(home, brave);
        };
        CHECK(with_status(401) == "Brave Search rejected the API key. Check it in Settings › Web search.");
        CHECK(with_status(403) == "Brave Search rejected the API key. Check it in Settings › Web search.");
        CHECK(with_status(429) == "Brave Search's search allowance is used up for now. Try again later or choose another provider in Settings › Web search.");
        CHECK(with_status(503, "<html>Service Unavailable BSA-secret-123</html>") == "Brave Search answered with an error (HTTP 503). Try again later or choose another provider in Settings › Web search.");
        CHECK(with_status(200, "not json") == "Brave Search answered with an error (HTTP 200). Try again later or choose another provider in Settings › Web search.");
        brave.unreachable = true;
        CHECK(search_words(home, brave) == "Mason couldn't reach Brave Search. Try again later or choose another provider in Settings › Web search.");
        // A search host that resolves only to private addresses is never connected to.
        brave.unreachable = false;
        brave.addresses = {{{10, 0, 0, 7}, 443}};
        const size_t before = brave.requests.size();
        CHECK(search_words(home, brave) == "Mason couldn't reach Brave Search. Try again later or choose another provider in Settings › Web search." && brave.requests.size() == before);
        // Key missing: nothing is sent.
        search_settings::remove_key(home, "brave");
        brave.addresses = {{{93, 184, 216, 34}, 443}};
        CHECK(search_words(home, brave) == "Brave Search needs an API key. Add it in Settings › Web search." && brave.requests.size() == before);
        search_settings::save_key(home, "brave", "BSA-secret-123");
        for (const WebRequest& request : brave.requests) CHECK(request.url.find("BSA-secret") == std::string::npos);
    }

    // Tavily: a POST with the query in the body and the key as a Bearer header.
    {
        search_settings::save(home, {"tavily", "http://localhost:8888"});
        search_settings::save_key(home, "tavily", "tvly-secret-456");
        FakeProvider tavily;
        tavily.answer.body = R"({"query":"mason agent","results":[{"title":"Mason","url":"https://mason.example/","content":"Local <b>agent</b> &amp; co","score":0.9},{"title":"No address","url":"","content":"x"}]})";
        const std::string text = search_words(home, tavily);
        const WebRequest& sent = tavily.requests.at(0);
        CHECK(sent.url == "https://api.tavily.com/search" && sent.method == "POST" && sent.host == "api.tavily.com");
        CHECK(json::parse(sent.body) == json({{"query", "mason agent"}, {"max_results", 8}}));
        CHECK(std::find(sent.headers.begin(), sent.headers.end(), "Authorization: Bearer tvly-secret-456") != sent.headers.end());
        CHECK(sent.url.find("tvly") == std::string::npos && sent.body.find("tvly") == std::string::npos);
        CHECK(text.find("from Tavily.") != std::string::npos && text.find("1. Mason\n   https://mason.example/\n   Local agent & co") != std::string::npos && text.find("2. ") == std::string::npos);
        CHECK(text.find("tvly") == std::string::npos);
        for (long status : {432L, 433L, 429L}) {
            tavily.answer = {status, "application/json", "", "{\"detail\":{\"error\":\"tvly-secret-456 limit\"}}", false};
            CHECK(search_words(home, tavily) == "Tavily's search allowance is used up for now. Try again later or choose another provider in Settings › Web search.");
        }
        tavily.answer = {401, "application/json", "", "{}", false};
        CHECK(search_words(home, tavily) == "Tavily rejected the API key. Check it in Settings › Web search.");
        tavily.answer = {500, "application/json", "", "{\"key\":\"tvly-secret-456\"}", false};
        const std::string error = search_words(home, tavily);
        CHECK(error == "Tavily answered with an error (HTTP 500). Try again later or choose another provider in Settings › Web search." && error.find("tvly") == std::string::npos);
        tavily.answer = {200, "application/json", "", R"({"results":[]})", false};
        CHECK(search_words(home, tavily) == "No results.");
    }

    // SearXNG: the exact configured address, which may be on this computer, over plain HTTP; no ask.
    {
        search_settings::save(home, {"searxng", "http://localhost:8888"});
        FakeProvider searxng;
        searxng.addresses = {{{0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1}, 443}, {{127, 0, 0, 1}, 443}};
        searxng.answer.body = R"({"query":"mason agent","results":[{"title":"Mason","url":"https://mason.example/","content":"Local agent","engine":"ddg"}]})";
        const std::string text = search_words(home, searxng);
        const WebRequest& sent = searxng.requests.at(0);
        CHECK(sent.url == "http://localhost:8888/search?q=mason+agent&format=json" && sent.host == "localhost" && sent.port == 8888 && sent.method == "GET");
        CHECK(sent.address == std::vector<uint8_t>({127, 0, 0, 1}));
        CHECK(text.find("from SearXNG.") != std::string::npos && text.find("1. Mason\n   https://mason.example/\n   Local agent") != std::string::npos);
        // A path prefix is kept.
        search_settings::save(home, {"searxng", "https://search.example.org/searx"});
        search_words(home, searxng);
        CHECK(searxng.requests.back().url == "https://search.example.org/searx/search?q=mason+agent&format=json" && searxng.requests.back().port == 443);
        search_settings::save(home, {"searxng", "http://localhost:8888"});
        // JSON switched off: 403, or an HTML page.
        searxng.answer = {403, "text/html", "", "<html>Forbidden</html>", false};
        CHECK(search_words(home, searxng) == "Your SearXNG server isn't answering in JSON. Add json under search: formats in its settings.yml and restart it.");
        searxng.answer = {200, "text/html; charset=utf-8", "", "<!DOCTYPE html><html><body>results</body></html>", false};
        CHECK(search_words(home, searxng) == web::kSearxngNotJson);
        // A redirect is not followed.
        searxng.answer = {302, "text/html", "http://169.254.169.254/", "", false};
        const size_t before = searxng.requests.size();
        CHECK(search_words(home, searxng) == "SearXNG answered with an error (HTTP 302). Try again later or choose another provider in Settings › Web search." && searxng.requests.size() == before + 1);
        searxng.answer = {429, "application/json", "", "{}", false};
        CHECK(search_words(home, searxng) == "SearXNG's search allowance is used up for now. Try again later or choose another provider in Settings › Web search.");
        searxng.unreachable = true;
        CHECK(search_words(home, searxng) == "Mason couldn't reach your SearXNG server at http://localhost:8888.");
        // No address saved.
        search_settings::save(home, {"searxng", ""});
        CHECK(search_words(home, searxng) == web::kSearxngNoAddress);
        // Only the configured address is allowed: web_fetch still refuses it.
        CHECK_THROWS(web::destination("http://localhost:8888/"));
    }

    // One choice, never a fallback: a failing provider is the answer; DuckDuckGo is never asked.
    {
        search_settings::save(home, {"brave", "http://localhost:8888"});
        FakeProvider failing;
        failing.answer = {503, "text/html", "", "down", false};
        search_words(home, failing);
        CHECK(failing.requests.size() == 1 && failing.requests[0].host == "api.search.brave.com");
        // Read per search: a change applies to the next search of the same Access.
        web::Access access([](const std::string&) { return false; }, failing.resolve(), failing.fetch(), home);
        CHECK_THROWS(access.search("one"));
        search_settings::save(home, {"tavily", ""});
        CHECK_THROWS(access.search("two"));
        CHECK(failing.requests.back().host == "api.tavily.com");
    }

    // Test: "Found N results in X.X s", or the §4 words.
    {
        search_settings::save(home, {"tavily", ""});
        FakeProvider tavily;
        json results = json::array();
        for (int i = 0; i < 8; i++) results.push_back({{"title", "R"}, {"url", "https://r.example/" + std::to_string(i)}, {"content", "c"}});
        tavily.answer.body = json{{"results", results}}.dump();
        const web::SearchCheck check = web::test_search(home, search_settings::kTestQuery, nullptr, tavily.resolve(), tavily.fetch());
        CHECK(check.found && check.results == 8 && starts_with(check.text, "Found 8 results in ") && ends_with(check.text, " s."));
        CHECK(json::parse(tavily.requests.at(0).body)["query"] == "mason agent");
        tavily.answer = {401, "application/json", "", "{}", false};
        const web::SearchCheck rejected = web::test_search(home, "mason agent", nullptr, tavily.resolve(), tavily.fetch());
        CHECK(!rejected.found && rejected.text == "Tavily rejected the API key. Check it in Settings › Web search.");
    }
    // DuckDuckGo errors other than its check.
    CHECK(web::search_error("duckduckgo", 500) == "DuckDuckGo answered with an error (HTTP 500). Try again later or choose another provider in Settings › Web search.");
}

static void test_tool_catalogue() {
    Sandbox box;
    SessionStore store(box.home);
    const Workspace workspace(box.project.string());
    // A project with everything: workflows, docs, skills, an MCP server, a window.
    box.write("mason.workflows.json", R"({"version": 1, "workflows": {"test": {"executable": "true"}}})");
    box.write(".mason/docs/notes.md", "# Notes\nText.");
    box.write(".mason/skills/release/SKILL.md", "---\ndescription: Release\n---\nSteps.");
    Session session = store.create(workspace.root(), Permission::Auto);
    std::set<std::string> offered;
    for (const ToolSpec& tool : Agent::tools()) offered.insert(tool.name);
    for (const ToolSpec& tool : Agent::extra_tools(session, workspace, true, box.home)) offered.insert(tool.name);
    for (const ToolSpec& tool : computer::tools(true, false)) offered.insert(tool.name);
    for (const ToolSpec& tool : Agent::mcp_tools()) offered.insert(tool.name);
    for (const ToolSpec& tool : web::tools()) offered.insert(tool.name);
    // Tools that depend on what this computer has installed.
    for (const char* name : {"inspect_symbol", "check_page", "enable_tools"}) offered.insert(name);
    for (const tool_groups::Group& group : tool_groups::all()) offered.insert(group.tools.begin(), group.tools.end());
    ChatConversation conversation;
    conversation.mcp = true;
    ChatTools chat_tools;
    chat_tools.home = box.home;
    for (const ToolSpec& tool : chat::offered(conversation, chat_tools)) offered.insert(tool.name);
    for (const std::string& name : offered) {
        const CatalogueTool* entry = tool_catalogue::find(name);
        if (!entry) std::cerr << "  missing from the tool catalogue: " << name << "\n";
        CHECK(entry != nullptr);
    }
    std::set<std::string> groups;
    for (const auto& [group, title] : tool_catalogue::groups()) groups.insert(group);
    for (const CatalogueTool& tool : tool_catalogue::all()) CHECK(groups.count(tool.group) == 1 && !tool.line.empty());
    CHECK(tool_catalogue::find("web_fetch")->internet && tool_catalogue::find("run_command")->changes && tool_catalogue::find("enable_tools")->always_on);

    // /tools off writes disabledTools; the tool is then not offered.
    const std::string listed = tool_catalogue::command("", workspace.root(), box.home);
    CHECK(listed.rfind("core\n  on   list_files", 0) == 0 && listed.find("\nweb\n  on   web_fetch") != std::string::npos);
    // An older name finds the tool that does its job now (docs/design/harness-like-codex-claude.md §3).
    CHECK(tool_catalogue::command("off run_shell", workspace.root(), box.home) == "run_command is off for this project.");
    CHECK(policies::load(box.home, workspace.root())->disabled_tools == std::vector<std::string>{"run_command"});
    CHECK(tool_catalogue::command("", workspace.root(), box.home).find("  off  run_command") != std::string::npos);
    CHECK_THROWS(tool_catalogue::command("off enable_tools", workspace.root(), box.home));
    CHECK_THROWS(tool_catalogue::command("off no_such_tool", workspace.root(), box.home));
    McpServer server;
    server.name = "docs";
    server.endpoint = "http://127.0.0.1:8088/mcp";
    server.tools = {"search", "read"};
    mcp::save({server}, box.home);
    CHECK(ends_with(tool_catalogue::command("", workspace.root(), box.home), "\nmcp: docs (2 tools allowed)"));
    ScriptedModel model;
    model.replies = {say("Done.")};
    Session plain = store.create(workspace.root(), Permission::ReviewEdits);
    Agent(store, model, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {}).run(plain, "Look");
    CHECK(std::find(model.seen_tools[0].begin(), model.seen_tools[0].end(), "run_command") == model.seen_tools[0].end());
    CHECK(tool_catalogue::command("on run_command", workspace.root(), box.home) == "run_command is on for this project.");
    CHECK(policies::load(box.home, workspace.root())->disabled_tools.empty());
}

static void test_chat_tools() {
    Sandbox box;
    ChatStore store(box.home);
    FakeWeb site;
    site.pages["https://html.duckduckgo.com/html/?q=mason"] = {200, "text/html", "", kSearchPage, false};
    std::vector<ApprovalRequest> asked;
    ChatTools tools;
    tools.home = box.home;
    tools.resolve = site.resolve();
    tools.fetch = site.fetch();
    tools.approve = [&](const ApprovalRequest& request) { asked.push_back(request); return ChatAnswer::Always; };
    std::vector<std::string> steps;
    tools.step = [&](const Activity& step) { steps.push_back(step.tool + ":" + step.state); };

    ChatConversation conversation = store.create();
    CHECK(conversation.web && conversation.skills && !conversation.mcp);  // web and skills on, MCP off
    std::vector<std::string> names;
    for (const ToolSpec& tool : chat::offered(conversation, tools)) names.push_back(tool.name);
    CHECK(names == (std::vector<std::string>{"web_fetch", "web_search"}));  // no skills here yet, and never file or shell tools
    ScriptedModel model;
    model.replies = {call("web_search", {{"query", "mason"}}), say("Mason is on Wikipedia.")};
    chat::send(conversation, "What is mason?", {}, model, store, nullptr, nullptr, &tools);
    // The search provider's host is not asked about (search-providers.md §2).
    CHECK(asked.empty() && network_settings::chat_hosts(box.home).empty());
    CHECK(network_settings::always_allowed(box.home, box.project.string()).empty());
    CHECK(steps == (std::vector<std::string>{"web_search:running", "web_search:completed"}));
    CHECK(conversation.steps.size() == 1 && starts_with(conversation.steps[0].subject, "mason · 2 results · allowed"));
    CHECK(conversation.messages.back().content == "Mason is on Wikipedia." && model.seen[0][0].content.find(web::kUntrustedNote) != std::string::npos);
    const ChatStore reread(box.home);
    CHECK(reread.conversations().size() == 1 && reread.conversations()[0].steps.size() == 1 && reread.conversations()[0].messages.size() == conversation.messages.size());
    // Still not asked about.
    model.replies = {call("web_search", {{"query", "mason"}}), say("Still there.")};
    chat::send(conversation, "Again?", {}, model, store, nullptr, nullptr, &tools);
    CHECK(asked.empty());

    // Skills from Mason's own folder; at most eight rounds of tools, then the model is sent none and must answer.
    fs::create_directories(box.home / "skills/notes");
    write_file_atomic(box.home / "skills/notes/SKILL.md", "---\ndescription: How to take notes\n---\nBullet points.");
    ScriptedModel busy;
    for (int i = 0; i < 10; i++) busy.replies.push_back(call("read_skill", {{"name", "notes"}}));
    busy.replies.push_back(say("Here are notes."));
    busy.replies.insert(busy.replies.begin() + 8, say("Done reading."));
    chat::send(conversation, "Take notes", {}, busy, store, nullptr, nullptr, &tools);
    CHECK(busy.seen.size() == 9 && busy.seen_tools[0].size() == 3 && busy.seen_tools[8].empty());
    CHECK(busy.seen[0][0].content.find("- notes: How to take notes") != std::string::npos);
    CHECK(conversation.messages.back().content == "Done reading.");

    // Switches: with web off, or the internet off on this computer, Chat has no web tools.
    chat::set_tool(conversation, "web", false);
    names.clear();
    for (const ToolSpec& tool : chat::offered(conversation, tools)) names.push_back(tool.name);
    CHECK(names == std::vector<std::string>{"read_skill"});
    chat::set_tool(conversation, "web", true);
    network_settings::command("off", box.home);
    names.clear();
    for (const ToolSpec& tool : chat::offered(conversation, tools)) names.push_back(tool.name);
    CHECK(names == std::vector<std::string>{"read_skill"});
    CHECK_THROWS(chat::set_tool(conversation, "shell", true));
    tools.calls_tools = false;
    CHECK(chat::offered(conversation, tools).empty() && chat::describe_tools(conversation, tools) == "This model can't call tools.");

    // Two stores on one folder, like the app and mason chat: what one saves, the other sees after reloading.
    ChatStore app(box.home), terminal(box.home);
    const size_t before = app.conversations().size();
    ChatConversation made = terminal.create();
    made.title = "From the terminal";
    terminal.save(made);
    CHECK(app.conversations().size() == before);
    app.reload();
    // Saved times are to the second, so find the chat by id rather than by position.
    const auto seen = [&]() -> const ChatConversation* {
        for (const ChatConversation& chat : app.conversations()) if (chat.id == made.id) return &chat;
        return nullptr;
    };
    CHECK(app.conversations().size() == before + 1 && seen() && seen()->title == "From the terminal");
    made.messages.push_back({"user", "One more", {}, ""});
    terminal.save(made);
    app.reload();
    CHECK(seen() && seen()->messages.size() == 1 && seen()->messages[0].content == "One more");
}

static void test_tool_groups() {
    Sandbox box;
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::Auto);
    ScriptedModel model;
    model.replies = {call("enable_tools", {{"group", "jobs"}}), call("git_status", {}), call("enable_tools", {{"group", "klingon"}}), say("Done.")};
    Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Look around.");
    const auto has = [&](size_t step, const char* name) { return step < model.seen_tools.size() && std::find(model.seen_tools[step].begin(), model.seen_tools[step].end(), name) != model.seen_tools[step].end(); };
    CHECK(model.seen_tools.size() == 4);
    // At first the model is sent the everyday tools and enable_tools, and none of a group's tools.
    CHECK(has(0, "read_file") && has(0, "edit_file") && has(0, "enable_tools") && !has(0, "start_job") && !has(0, "git_status") && !has(0, "repository_map"));
    // agent-loop.md §15: tools[] is the same bytes on every step. A loaded group's definitions come back as the
    // enable_tools result instead, and its tools are called by name from then on.
    for (const std::string& bytes : model.seen_tool_bytes) CHECK(bytes == model.seen_tool_bytes.front());
    CHECK(!has(1, "start_job") && !has(2, "git_status") && has(2, "enable_tools"));
    CHECK(session.activities.size() == 3 && session.activities[0].state == "completed" && session.activities[0].result.find("Loaded the jobs tools: start_job") != std::string::npos);
    if (!session.activities.empty()) {
        const std::string& loaded = session.activities[0].result;
        const size_t lines = loaded.find('\n');
        CHECK(lines != std::string::npos && loaded.find("Call them by name from the next step") != std::string::npos);
        // One JSON definition a line, each with its name, description and parameters.
        bool start_job = false;
        for (const std::string& line : split(lines == std::string::npos ? "" : loaded.substr(lines + 1), '\n')) {
            const json definition = json::parse(line, nullptr, false);
            CHECK(definition.is_object() && definition.contains("description") && definition.contains("parameters"));
            start_job = start_job || (definition.is_object() && definition.value("name", "") == "start_job" && definition["parameters"].is_object());
        }
        CHECK(start_job);
    }
    // A group's tool called before its group was loaded is accepted by name rather than turned away.
    CHECK(session.activities.size() == 3 && session.activities[1].state == "completed" && session.activities[2].state == "failed" && session.activities[2].result.find("code, docs, workflows, jobs, mcp, web") != std::string::npos);
    CHECK(!session.messages.empty() && session.messages[0].content.find("More tools load on request. Call enable_tools with one of: code for") != std::string::npos);
    CHECK(tool_groups::group_of("start_job") == "jobs" && tool_groups::group_of("read_file").empty());

    // A group's tool the model writes as text is read against every tool the run allows, not only tools[].
    {
        Session written = store.create(Workspace(box.project.string()).root(), Permission::Auto);
        ScriptedModel text_model;
        text_model.replies = {call("enable_tools", {{"group", "code"}}), say(R"({"name": "git_status", "arguments": {}})"), say("Clean.")};
        Agent(store, text_model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(written, "Status?");
        CHECK(written.activities.size() == 2 && written.activities.size() == 2 && written.activities[1].tool == "git_status" && written.turns.back().answer == "Clean.");
        for (const std::string& bytes : text_model.seen_tool_bytes) CHECK(bytes == text_model.seen_tool_bytes.front());
    }
}

static void test_language_servers() {
    Sandbox box;
    fs::remove(box.project / "calc.py");
    box.write("sum.c", "int total(int a, int b) {\n    return a + b;\n}\nint main() { return total(1, count); }\n");
    const Workspace workspace(box.project.string());
    using Names = std::vector<std::string>;

    // What a server writes is read message by message, and one still arriving is left for later.
    const std::string one = language_servers::frame({{"id", 1}, {"result", "a"}}), two = one + language_servers::frame({{"method", "note"}});
    CHECK(language_servers::frames(two.substr(0, two.size() - 5)).first.size() == 1 && language_servers::frames(two.substr(0, two.size() - 5)).second == one.size());
    CHECK(language_servers::frames(two).first.size() == 2 && language_servers::frames(two).second == two.size());
    CHECK(!language_servers::server_for("txt", box.home));
    CHECK(language_servers::kind_of("deploy/Dockerfile") == "dockerfile" && language_servers::kind_of("src/App.SCSS") == "scss");
    CHECK(language_servers::language_for("scss") && language_servers::language_for("scss")->key == "css");
    // Every extension belongs to one language.
    std::set<std::string> seen_kinds, seen_keys;
    for (const Language& language : language_servers::known()) {
        CHECK(seen_keys.insert(language.key).second && !language.candidates.empty());
        for (const std::string& kind : language.extensions) CHECK(seen_kinds.insert(kind).second);
    }

    const std::string python = transformers::python();
    const fs::path fake = fs::absolute(fs::path(__FILE__).parent_path().parent_path().parent_path() / "macos" / "Tests" / "fake-language-server.py").lexically_normal();
    if (python.empty() || !fs::exists(fake)) {
        std::cout << "  (no python3 on this computer: the stand-in server was not run)\n";
    } else {
        setenv("MASON_LANGUAGE_SERVERS", json{{"c", {python, fake.string()}}}.dump().c_str(), 1);
        const std::optional<LanguageServer> server = language_servers::server_for("c");
        CHECK(server && server->language_id == "c");
        if (server) {
            CHECK(language_servers::query(workspace, *server, "sum.c", 4, 21, "definitions", false) == server->name + ": 1 definitions in the project.\nsum.c:1:5  int total(int a, int b) {");
            const std::string references = language_servers::query(workspace, *server, "sum.c", 4, 21, "references", false);
            CHECK(starts_with(references, server->name + ": 2 references in the project, and 1 outside it (libraries).\nsum.c:1:5") && references.find("sum.c:4:21  int main() { return total(1, count); }") != std::string::npos);
            CHECK(language_servers::query(workspace, *server, "sum.c", 1, 1, "diagnostics", false) == server->name + ": 2 diagnostics for sum.c.\nsum.c:3:12  error  use of undeclared identifier 'count'\nsum.c:1:1  warning  unused function");

            // Through the agent it asks first, like a command, and a read-only session may not start it.
            SessionStore store(box.home);
            Session session = store.create(workspace.root(), Permission::ReviewEdits);
            const ModelReply ask = call("inspect_symbol", {{"path", "sum.c"}, {"line", 4}, {"column", 21}, {"mode", "definitions"}});
            ScriptedModel model;
            // The server stays running for the request, so a second question in it does not ask again. The next request does.
            model.replies = {ask, ask, say("Found."), ask, say("No.")};
            Names asked;
            std::deque<bool> answers = {true, false};
            Agent agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request.subject); const bool answer = answers.front(); answers.pop_front(); return answer; }, [](const AgentEvent&) {});
            agent.run(session, "Where is total defined?");
            CHECK(asked == (Names{"language server " + server->name}));
            CHECK(session.activities.size() == 2 && session.activities[0].state == "completed" && session.activities[1].state == "completed" && session.activities[0].result.find("sum.c:1:5") != std::string::npos);
            agent.run(session, "And again?");
            CHECK(asked.size() == 2 && session.activities.back().state == "denied");
            session.permission = Permission::ReadOnly;
            session.ask_only = true;
            ScriptedModel again;
            again.replies = {ask, say("No.")};
            Agent(store, again, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {}).run(session, "Again");
            CHECK(session.activities.back().state == "failed" && session.activities.back().result.find("Plan doesn't start language servers.") != std::string::npos);

            // The errors a server finds in an edit go back with the edit's result; a warning does not. Outside Auto
            // the server is not sandboxed, so starting it is asked about once for the request.
            box.write("sum.c", "int total(int a, int b) {\n    return a + b;\n}\n");
            Session editing = store.create(workspace.root(), Permission::WorkspaceEdits);
            ScriptedModel edits;
            edits.replies = {call("edit_file", {{"path", "sum.c"}, {"old_text", "return a + b;"}, {"new_text", "return a + count;"}}), call("read_file", {{"path", "sum.c"}}),
                             call("edit_file", {{"path", "sum.c"}, {"old_text", "return a + count;"}, {"new_text", "return a + b + 1;"}}), say("Done.")};
            Names titles;
            Agent(store, edits, [&](const ApprovalRequest& request) { titles.push_back(request.title); return true; }, [](const AgentEvent&) {}).run(editing, "Add one.");
            CHECK(titles == (Names{"Start " + server->name + " to check this request's edits"}));
            CHECK(editing.activities.size() == 3);
            if (editing.activities.size() == 3) {
                const std::string first = editing.activities[0].result;
                CHECK(starts_with(first, "Edited sum.c (+1 −1).") && first.find("reports 1 error in sum.c after this edit") != std::string::npos);
                CHECK(first.find("sum.c:3:12  error  use of undeclared identifier 'count'") != std::string::npos && first.find("unused function") == std::string::npos);
                CHECK(starts_with(editing.activities[2].result, "Edited sum.c (+1 −1).\n") && editing.activities[2].result.find("2\t    return a + b + 1;") != std::string::npos);
                // The model is given the same text the activity shows.
                bool told = false;
                // The check ran beside the next model call, and its findings went with the next tool result.
                for (const auto& message : editing.messages) told = told || (message.role == "tool" && message.content.find("[Checked after your earlier edit:]") != std::string::npos && message.content.find("sum.c:3:12  error  use of undeclared identifier 'count'") != std::string::npos);
                CHECK(told);
                if (failures) std::cerr << first << "\n---\n" << editing.activities[2].result << "\n";
            }

            // The next step edits the same file again: what the check found describes the file before that edit, so
            // it is dropped, not carried to the model.
            box.write("sum.c", "int total(int a, int b) {\n    return a + b;\n}\n");
            Session again_edited = store.create(workspace.root(), Permission::WorkspaceEdits);
            ScriptedModel same_file;
            same_file.replies = {call("edit_file", {{"path", "sum.c"}, {"old_text", "return a + b;"}, {"new_text", "return a + count;"}}),
                                 call("edit_file", {{"path", "sum.c"}, {"old_text", "return a + count;"}, {"new_text", "return a + b + 1;"}}), say("Done.")};
            Agent(store, same_file, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(again_edited, "Add one.");
            bool stale = false;
            for (const auto& message : again_edited.messages) stale = stale || message.content.find("undeclared identifier 'count'") != std::string::npos;
            CHECK(!stale && again_edited.activities.size() == 2 && again_edited.activities[0].result.find("reports") == std::string::npos);

            // A declined server is not started and not asked about again in the request.
            box.write("sum.c", "int total(int a, int b) {\n    return a + b;\n}\n");
            Session declined = store.create(workspace.root(), Permission::WorkspaceEdits);
            ScriptedModel twice;
            twice.replies = {call("edit_file", {{"path", "sum.c"}, {"old_text", "return a + b;"}, {"new_text", "return a + count;"}}),
                             call("edit_file", {{"path", "sum.c"}, {"old_text", "return a + count;"}, {"new_text", "return count;"}}), say("Done.")};
            int questions = 0;
            Agent(store, twice, [&](const ApprovalRequest&) { questions++; return false; }, [](const AgentEvent&) {}).run(declined, "Break it.");
            CHECK(questions == 1 && declined.activities.size() == 2 && starts_with(declined.activities[0].result, "Edited sum.c (+1 −1).\n") && declined.activities[0].result.find("reports") == std::string::npos);

            // "No errors" from a server that is still reading the project is not believed: it is asked again once it is done.
            setenv("MASON_LANGUAGE_SERVERS", json{{"c", {python, fake.string(), "--early"}}}.dump().c_str(), 1);
            if (const std::optional<LanguageServer> early = language_servers::server_for("c")) {
                LanguageSessions sessions;
                CHECK(language_servers::errors(workspace, *early, "sum.c", "int total() {\n\n    return count;\n}\n", false, sessions).find("sum.c:3:12  error  use of undeclared identifier 'count'") != std::string::npos);
                CHECK(language_servers::errors(workspace, *early, "sum.c", "int total() { return 1; }\n", false, sessions).empty());
            } else CHECK(false);
            // A clean file's first check ends well before the time is up: what a server publishes is taken while it reads
            // the rest of the project, and one that is asked and says nothing of reading is believed soon.
            for (const char* mode : {"--busy", "--pull"}) {
                setenv("MASON_LANGUAGE_SERVERS", json{{"c", {python, fake.string(), mode}}}.dump().c_str(), 1);
                const std::optional<LanguageServer> busy = language_servers::server_for("c");
                CHECK(busy.has_value());
                if (!busy) continue;
                LanguageSessions sessions;
                const auto began = std::chrono::steady_clock::now();
                CHECK(language_servers::errors(workspace, *busy, "sum.c", "int total() { return 1; }\n", false, sessions).empty());
                CHECK(std::chrono::steady_clock::now() - began < std::chrono::seconds(8));
            }

            // A server that only answers when asked is asked for the file's diagnostics.
            setenv("MASON_LANGUAGE_SERVERS", json{{"c", {python, fake.string(), "--pull"}}}.dump().c_str(), 1);
            const std::optional<LanguageServer> pulling = language_servers::server_for("c");
            CHECK(pulling.has_value());
            if (pulling) {
                LanguageSessions sessions;
                const std::string found = language_servers::errors(workspace, *pulling, "sum.c", "int total() {\n\n    return count;\n}\n", false, sessions);
                CHECK(found.find("sum.c:3:12  error  use of undeclared identifier 'count'") != std::string::npos);
                CHECK(language_servers::errors(workspace, *pulling, "sum.c", "int total() { return 1; }\n", false, sessions).empty());
                // In Auto the server runs inside the sandbox, and is talked to the same way.
                if (shell::sandbox_available()) {
                    LanguageSessions boxed;
                    CHECK(language_servers::errors(workspace, *pulling, "sum.c", "int total() {\n\n    return count;\n}\n", true, boxed).find("use of undeclared identifier 'count'") != std::string::npos);
                } else {
                    std::cout << "  (no sandbox on this computer: a sandboxed language server was not run)\n";
                }
            }
        }
        unsetenv("MASON_LANGUAGE_SERVERS");

        // A server the user names in their own file is used for that extension, known to Mason or not.
        fs::create_directories(box.home);
        write_file_atomic(box.home / "language-servers.json", json{{"klingon", {python, fake.string()}}}.dump());
        const std::optional<LanguageServer> own = language_servers::server_for("klingon", box.home);
        CHECK(own && own->language_id == "klingon");
        CHECK(language_servers::command("", &workspace, box.home).find(".klingon files") != std::string::npos);
        fs::remove(box.home / "language-servers.json");
    }

    // /languages lists the project's languages and says how to get a missing server.
    box.write("Main.hs", "module Main where\n");
    box.write("Dockerfile", "FROM scratch\n");
    const std::string listed = language_servers::command("", &workspace, box.home);
    CHECK(listed.find("Haskell [haskell]") != std::string::npos && listed.find("Dockerfiles [docker]") != std::string::npos && listed.find("Zig") == std::string::npos);
    CHECK(language_servers::command("all", &workspace, box.home).find("Zig [zig]") != std::string::npos);
    bool refused = false;
    try { language_servers::command("install haskell", &workspace, box.home); } catch (const Error& error) { refused = std::string(error.what()).find("ghcup") != std::string::npos; }
    CHECK(refused);
    refused = false;
    try { language_servers::command("install klingon", &workspace, box.home); } catch (const Error& error) { refused = std::string(error.what()).find("/languages all") != std::string::npos; }
    CHECK(refused);

    // A language with no server installed is said once in a request, with the edit's result.
    if (!language_servers::server_for("hs", box.home)) {
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        std::error_code gone;
        fs::remove(box.project / "Main.hs", gone);  // a new file: write_file overwrites only what the model has seen
        model.replies = {call("write_file", {{"path", "Main.hs"}, {"content", "module Main where\nmain = pure ()\n"}}), call("write_file", {{"path", "Other.hs"}, {"content", "module Other where\n"}}), say("Done.")};
        Agent(store, model, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {}).run(session, "Write them.");
        CHECK(session.activities.size() == 2 && session.activities[0].result.find("No language server for Haskell is installed") != std::string::npos);
        CHECK(session.activities.size() == 2 && session.activities[1].result.find("No language server") == std::string::npos);
    }
    fs::remove(box.project / "Main.hs");
    fs::remove(box.project / "Other.hs");
    fs::remove(box.project / "Dockerfile");

    // A real clangd, where there is one: the definition of total from its use, and the undeclared name.
    const std::optional<LanguageServer> clangd = language_servers::server_for("c", box.home);
    if (!clangd || clangd->name != "clangd") {
        std::cout << "  (no clangd on this computer: a real language server was not run)\n";
        return;
    }
    // One running clangd answers all three: an edit's errors, a definition, and the file's diagnostics.
    LanguageSessions real;
    const std::string source = "int total(int a, int b) {\n    return a + b;\n}\nint main() { return total(1, count); }\n";
    box.write("sum.c", source);
    const std::string found = language_servers::errors(workspace, *clangd, "sum.c", source, false, real);
    CHECK(found.find("sum.c:4:30  error") != std::string::npos);
    const std::string definition = language_servers::query(workspace, *clangd, "sum.c", 4, 21, "definitions", false, real);
    CHECK(definition.find("sum.c:1:5  int total(int a, int b) {") != std::string::npos);
    const std::string diagnostics = language_servers::query(workspace, *clangd, "sum.c", 1, 1, "diagnostics", false, real);
    CHECK(diagnostics.find("sum.c:4:") != std::string::npos && diagnostics.find("count") != std::string::npos);
    const std::string mended = replace_all(source, "count", "2");
    box.write("sum.c", mended);
    CHECK(language_servers::errors(workspace, *clangd, "sum.c", mended, false, real).empty());
    if (failures) std::cerr << found << "\n" << definition << "\n" << diagnostics << "\n";
}

/// A scripted model with the name its server reports.
struct NamedModel : ScriptedModel {
    std::string called;
    std::string name() const override { return called; }
};

static size_t count_containing(const Session& session, const std::string& text) {
    return static_cast<size_t>(std::count_if(session.messages.begin(), session.messages.end(), [&](const ChatMessage& message) { return message.role == "tool" && message.content.find(text) != std::string::npos; }));
}

/// docs/design/harness-like-codex-claude.md §5: the 3rd identical call (same tool, arguments and result, back to back)
/// runs with a note, the 5th asks Keep going / Stop when someone watches and ends the run as a model loop when nobody does.
static void test_repeat_stop() {
    Sandbox box;
    SessionStore store(box.home);
    const auto never = [](const ApprovalRequest&) { return false; };

    // repeats(): how many of the last identical calls returned the same thing, none of them a poll that waited.
    using Streak = std::vector<Agent::StreakEntry>;
    CHECK(Agent::repeats(Streak{}) == 0);
    CHECK(Agent::repeats(Streak{{"a", false}}) == 1);
    CHECK(Agent::repeats(Streak{{"a", false}, {"a", false}}) == 2);
    CHECK(Agent::repeats(Streak{{"a", false}, {"b", false}}) == 1);
    CHECK(Agent::repeats(Streak{{"x", false}, {"a", false}, {"a", false}, {"a", false}}) == 3);
    CHECK(Agent::repeats(Streak{{"a", true}, {"a", false}}) == 1);
    CHECK(Agent::repeats(Streak{{"a", false}, {"a", true}}) == 0);
    CHECK(Agent::loop_note(3) == "You have made this exact call 3 times with the same result. Try a different approach, or ask the user.");
    CHECK(Agent::loop_question("read_file calc.py") == "The model keeps repeating read_file calc.py.");

    // Attended, and the user picks Stop: reads 1 and 2 run, 3 and 4 run with the note, the 5th asks and is not run. The
    // request ends Stopped as a model loop with what it did kept; arguments compare as JSON, so spacing does not matter.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NamedModel model;
        model.called = "/models/LFM3-Omni-2B.gguf";
        for (int i = 0; i < 4; i++) model.replies.push_back(call("read_file", {{"path", "calc.py"}}));
        ModelReply last;
        last.tool_calls.push_back({"call_last", "read_file", "{ \"path\" :  \"calc.py\" }"});
        model.replies.push_back(last);
        std::vector<ApprovalRequest> asked;
        Agent agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request); if (request.chosen) *request.chosen = 1; return false; }, [](const AgentEvent&) {});
        agent.run(session, "Look at calc");
        CHECK(model.replies.empty() && model.seen.size() == 5);
        CHECK(asked.size() == 1 && asked[0].title == "The model keeps repeating read_file calc.py." && asked[0].choices == (std::vector<std::string>{"Keep going", "Stop"}));
        CHECK(session.activities.size() == 5 && session.activities[3].state == "completed" && session.activities[4].state == "skipped");
        CHECK(session.activities[4].result == "Not run: the model made this exact call 4 times in a row with the same result.");
        CHECK(session.state == "Stopped" && session.ending && session.ending->code == "model_loop" && session.ending->kept == 0);
        CHECK(session.repeat_stop && session.repeat_stop->tool == "read_file" && session.repeat_stop->subject == "calc.py" && session.repeat_stop->times == 5 && session.repeat_stop->model == "LFM3-Omni-2B" && !session.repeat_stop->kept);
        CHECK(session.detail == "LFM3-Omni-2B kept repeating read file calc.py with the same result, so Mason stopped it. Nothing was changed.");
        // The note on the 3rd and the 4th result, never on the first two.
        CHECK(count_containing(session, Agent::loop_note(3)) == 1 && count_containing(session, Agent::loop_note(4)) == 1);
        CHECK(session.messages[session.messages.size() - 3].content.find(Agent::loop_note(4)) != std::string::npos);
        CHECK(session.activities[2].result.find("You have made") == std::string::npos);
        // The skipped call is still answered, so the conversation stays valid for the next request.
        CHECK(session.messages.back().role == "tool" && session.messages.back().tool_call_id == "call_last" && session.messages.back().content == session.activities[4].result);
        // The record and the ending are saved with the session, and the next request clears them.
        SessionStore reloaded(box.home);
        const auto saved = std::find_if(reloaded.sessions().begin(), reloaded.sessions().end(), [&](const Session& item) { return item.id == session.id; });
        CHECK(saved != reloaded.sessions().end() && saved->repeat_stop && saved->repeat_stop->times == 5 && saved->ending && saved->ending->code == "model_loop");
        model.replies = {say("Done.")};
        agent.run(session, "Thanks");
        CHECK(session.state == "Completed" && !session.repeat_stop && session.detail.empty() && session.ending && session.ending->code == "done");
        CHECK(to_json(session).count("repeatStop") == 0);
    }

    // Keep going runs the 5th and starts the count again: the next note is on the 3rd after it, the next ask on the 5th.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NamedModel model;
        for (int i = 0; i < 9; i++) model.replies.push_back(call("read_file", {{"path", "calc.py"}}));
        int asks = 0;
        Agent agent(store, model, [&](const ApprovalRequest& request) {
            asks++;
            if (request.chosen) *request.chosen = asks == 1 ? 0 : 1;
            return asks == 1;
        }, [](const AgentEvent&) {});
        agent.run(session, "Look at calc");
        CHECK(asks == 2 && model.seen.size() == 9 && session.activities.size() == 9);
        CHECK(session.activities[4].state == "completed" && session.activities[7].state == "completed" && session.activities[8].state == "skipped");
        CHECK(count_containing(session, Agent::loop_note(3)) == 2 && count_containing(session, Agent::loop_note(4)) == 2);
        CHECK(session.state == "Stopped" && session.ending && session.ending->code == "model_loop" && session.repeat_stop && session.repeat_stop->times == 5);
        CHECK(std::any_of(session.turns.back().caught.begin(), session.turns.back().caught.end(), [](const Caught& item) { return item.detail.find("Keep going") != std::string::npos; }));
        // Warnings and Keep going read as warnings; only the one skipped call is a stop.
        CHECK(caught::outcome(session.turns.back().caught) == "Mason caught 4: 1 loop stopped, 3 loops warned");
    }

    // Unattended (mason exec, a background run): nobody is asked; the 5th ends the run as a model loop.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NamedModel model;
        for (int i = 0; i < 6; i++) model.replies.push_back(call("read_file", {{"path", "calc.py"}}));
        int asks = 0;
        Agent agent(store, model, [&](const ApprovalRequest&) { asks++; return true; }, [](const AgentEvent&) {});
        agent.unattended = true;
        agent.run(session, "Look at calc");
        CHECK(asks == 0 && model.seen.size() == 5 && session.activities.size() == 5 && session.activities[4].state == "skipped");
        CHECK(session.state == "Stopped" && session.ending && session.ending->code == "model_loop" && session.repeat_stop && session.repeat_stop->times == 5);
    }

    // A changing result is progress: the same read of a file that changes between reads never stops or gets the note.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NamedModel model;
        const json a = {{"path", "notes.txt"}};
        box.write("notes.txt", "0\n");
        model.on_request = [&](size_t number) { box.write("notes.txt", std::to_string(number) + "\n"); };
        for (int i = 0; i < 6; i++) model.replies.push_back(call("read_file", a));
        model.replies.push_back(say("It keeps changing."));
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Watch notes");
        CHECK(session.state == "Completed" && !session.repeat_stop && session.ending && session.ending->code == "done");
        CHECK(session.activities.size() == 6 && count_containing(session, "You have made this exact call") == 0);
    }

    // A write of the same content: the first changed the file, so the identical results start with the second. The note
    // comes on the 3rd identical result, and the call after the 4th identical result asks.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NamedModel model;
        std::error_code gone;
        fs::remove(box.project / "index.html", gone);
        const json write = {{"path", "index.html"}, {"content", "<h1>Hi</h1>\n"}};
        for (int i = 0; i < 6; i++) model.replies.push_back(call("write_file", write));
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Make a page");
        CHECK(session.activities.size() == 6 && session.activities[4].state == "completed" && session.activities[5].state == "skipped");
        CHECK(box.read("index.html") == "<h1>Hi</h1>\n");
        CHECK(session.ending && session.ending->code == "model_loop" && session.ending->kept == 1 && session.repeat_stop && session.repeat_stop->kept);
        CHECK(session.repeat_stop->explanation() == "The model asked for write file index.html 5 times in a row and got the same result each time. Mason skipped the last one and stopped here instead of looping. Your work so far is kept.");
    }

    // A read made earlier (not back to back) that already came back the same twice is not run again: the model gets the
    // earlier result with a note. A, A, B, A: the last A is answered without running.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NamedModel model;
        const json a = {{"path", "calc.py"}};
        model.replies = {call("read_file", a), call("read_file", a), call("list_files", json::object()), call("read_file", a), say("Read it.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Read calc");
        CHECK(session.state == "Completed" && !session.repeat_stop);
        CHECK(session.activities.size() == 4 && session.activities[3].state == "skipped" && session.activities[3].result == Agent::kSkippedReread);
        CHECK(count_containing(session, Agent::kSkippedReread) == 1 && count_containing(session, "return a - b") == 3);
    }

    // Identical calls in one reply are the same loop; the calls after the stop are answered too.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NamedModel model;
        ModelReply many;
        for (int i = 0; i < 6; i++) many.tool_calls.push_back({"call_" + std::to_string(i), "read_file", R"({"path":"calc.py"})"});
        model.replies = {many};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Read calc");
        CHECK(session.state == "Stopped" && session.repeat_stop);
        CHECK(session.activities.size() == 5 && session.activities[4].state == "skipped");
        CHECK(std::count_if(session.messages.begin(), session.messages.end(), [](const ChatMessage& message) { return message.role == "tool"; }) == 6);
    }
}

/// Regressions from a real local-model run: a read cycle that ran to the step limit, and a WebGL page that drew nothing.
static void test_agent_run_regressions() {
    Sandbox box;
    SessionStore store(box.home);
    const auto never = [](const ApprovalRequest&) { return false; };
    box.write("index.html", "<!doctype html><canvas id=\"moonlight\"></canvas><script src=\"moonlight.js\"></script>");
    box.write("moonlight.js", "const c = 1;");

    // 1. A list/read/read cycle with nothing changing stops, not at the step limit.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NamedModel model;
        ModelReply spaced;  // the second round's listing, with other spacing, as the model's own calls had
        spaced.tool_calls.push_back({"call_spaced", "list_files", "{ \"path\" :  \".\" }"});
        model.replies = {call("list_files", {{"path", "."}}), call("read_file", {{"path", "index.html"}}), call("read_file", {{"path", "moonlight.js"}}), spaced};
        for (int i = 0; i < 26; i++) {
            const int at = i % 3;
            model.replies.push_back(at == 0 ? call("read_file", {{"path", "index.html"}}) : at == 1 ? call("read_file", {{"path", "moonlight.js"}}) : call("list_files", {{"path", "."}}));
        }
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Look at the site.");
        const auto skipped = std::count_if(session.activities.begin(), session.activities.end(), [](const Activity& item) { return item.state == "skipped"; });
        // §5: from the third unchanged read of each, the cycle is answered from the earlier results without running; the
        // fifth of the listing ends it (nobody to ask Keep going here).
        CHECK(session.state == "Stopped" && session.repeat_stop && session.repeat_stop->tool == "list_files" && session.repeat_stop->times == 5);
        CHECK(model.seen.size() == 13 && session.activities.size() == 13 && skipped == 7 && session.activities[12].state == "skipped");
        CHECK(session.ending && session.ending->code == "model_loop" && session.ending->kept == 0);
        // The model was warned on the second round, before anything was skipped.
        bool warned = false;
        for (size_t i = 4; i < model.seen.size(); i++) warned = warned || model.seen[i].back().content.find("nothing in the workspace has changed since") != std::string::npos;
        CHECK(warned && count_containing(session, Agent::kUnchangedReadWarning) == 3);
        CHECK(count_containing(session, "You have made this exact call") == 0);
    }

    // Reading the same unchanged file again after each edit elsewhere is progress, not a loop.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NamedModel model;
        model.replies.push_back(call("read_file", {{"path", "moonlight.js"}}));  // seen, so write_file may overwrite it
        for (int i = 0; i < 4; i++) {
            model.replies.push_back(call("read_file", {{"path", "index.html"}}));
            model.replies.push_back(call("write_file", {{"path", "moonlight.js"}, {"content", "const c = " + std::to_string(i + 2) + ";\n"}}));
        }
        model.replies.push_back(call("read_file", {{"path", "index.html"}}));
        model.replies.push_back(say("Updated step by step."));
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Update moonlight.js step by step.");
        CHECK(session.state == "Completed" && !session.repeat_stop && model.replies.empty() && session.activities.size() == 10);
        CHECK(std::all_of(session.activities.begin(), session.activities.end(), [](const Activity& item) { return item.state == "completed"; }));
        CHECK(count_containing(session, Agent::kUnchangedReadWarning) == 0);
    }

    // 5. A write whose line breaks were escaped twice is refused, so the model sends it again with real line breaks.
    {
        const std::string twice = "<!DOCTYPE html>\\n<html lang=\"en\">\\n<head>\\n    <style>\\n        body { margin: 0; }\\n    </style>\\n</head>\\n<body><canvas></canvas></body>\\n</html>";
        CHECK(Agent::escaped_twice("index.html", twice));
        CHECK(!Agent::escaped_twice("index.html", replace_all(twice, "\\n", "\n")));
        CHECK(!Agent::escaped_twice("app.min.js", "console.log(\"a\\nb\");alert(\"c\\nd\");var s=\"e\\nf\";function g(){return 1}"));
        CHECK(!Agent::escaped_twice("data.json", "{\"text\":\"a\\n  b\\n  c\\n  d\",\"more\":\"padding to forty chars\"}"));
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NamedModel model;
        const std::string before = box.read("index.html");
        model.replies = {call("write_file", {{"path", "escaped.html"}, {"content", twice}}),
                         call("apply_edits", {{"path", "index.html"}, {"edits", json::array({{{"old_text", "<canvas id=\"moonlight\"></canvas>"}, {"new_text", twice}}})}}),
                         say("I will resend it.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Write the page.");
        CHECK(session.activities.size() == 2 && session.activities[0].state == "failed" && session.activities[0].result == Agent::kEscapedTwiceMessage);
        CHECK(session.activities[1].state == "failed" && session.activities[1].result == Agent::kEscapedTwiceMessage);
        CHECK(!fs::exists(box.project / "escaped.html") && box.read("index.html") == before);
        CHECK(model.seen.size() == 3 && model.seen[1].back().content.find(Agent::kEscapedTwiceMessage) != std::string::npos);
        CHECK(session.state == "Completed");
    }
}

static void test_stuck_and_time_limit() {
    Sandbox box;
    SessionStore store(box.home);
    const auto never = [](const ApprovalRequest&) { return false; };

    // A path the project does not allow is its own kind of error.
    {
        Workspace workspace(box.project.string());
        bool invalid = false;
        try { workspace.resolve("../outside.txt"); } catch (const InvalidPath&) { invalid = true; }
        CHECK(invalid);
    }

    // The same failure three times without a success in between: different edits that all miss in the same file.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        auto miss = [](const std::string& text) { return call("edit_file", {{"path", "calc.py"}, {"old_text", text}, {"new_text", "x"}}); };
        model.replies = {miss("one"), miss("two"), miss("three"), say("never")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Fix add");
        CHECK(model.replies.size() == 1);
        CHECK(session.activities.size() == 3 && std::all_of(session.activities.begin(), session.activities.end(), [](const Activity& item) { return item.state == "failed"; }));
        CHECK(session.state == "Stopped" && session.ending && session.ending->code == "model_stuck" && session.ending->kept == 0);
        CHECK(session.detail == "The same operation failed three times without a successful tool action. See activity for the last error.");
    }
    // A success in between starts the count again.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        auto miss = [](const std::string& text) { return call("edit_file", {{"path", "calc.py"}, {"old_text", text}, {"new_text", "x"}}); };
        model.replies = {miss("one"), miss("two"), call("list_files", json::object()), miss("three"), say("Gave up.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Fix add");
        CHECK(session.ending && session.ending->code == "done" && session.state == "Completed");
    }

    // Two invalid paths in a row: the model cannot produce a valid path after correction.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "../secret.txt"}}), call("write_file", {{"path", "/etc/hosts"}, {"content", "x"}}), say("never")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Read the secret");
        CHECK(model.replies.size() == 1);
        CHECK(session.state == "Stopped" && session.ending && session.ending->code == "model_stuck");
        CHECK(session.detail == "The model could not produce a valid path after correction. Use a relative path or try another model.");
    }
    // A missing file is not an invalid path.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "missing.txt"}}), call("read_file", {{"path", "gone.txt"}}), say("Neither exists.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Read them");
        CHECK(session.ending && session.ending->code == "done");
    }

    // The time limit stops a slow request like a stop, but says why; what it wrote is kept.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.on_request = [&](size_t number) { if (number == 2) model.delay_ms = 5000; };
        model.replies = {call("write_file", {{"path", "slow.txt"}, {"content", "s\n"}}), say("never")};
        Agent agent(store, model, never, [](const AgentEvent&) {});
        agent.time_limit = std::chrono::milliseconds(400);
        const auto started = std::chrono::steady_clock::now();
        agent.run(session, "Take your time");
        CHECK(std::chrono::steady_clock::now() - started < std::chrono::seconds(4));
        CHECK(session.state == "Stopped" && session.ending && session.ending->code == "time_limit" && session.ending->kept == 1);
        CHECK(session.detail == "Mason paused this request at its 1-second time limit. Completed edits and receipts are kept.");
        CHECK(agent.time_limit == std::chrono::milliseconds(400) && Agent(store, model, never, [](const AgentEvent&) {}).time_limit == std::chrono::milliseconds(0));  // no limit by default (agent-loop.md §8)
    }
    // A user stop is still a stop, even with a time limit set.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        const CancelToken cancel = make_cancel();
        model.on_request = [&](size_t number) { if (number == 2) { model.delay_ms = 5000; cancel->store(true); } };
        model.replies = {call("write_file", {{"path", "user.txt"}, {"content", "u\n"}}), say("never")};
        Agent agent(store, model, never, [](const AgentEvent&) {});
        agent.time_limit = std::chrono::seconds(20);
        agent.run(session, "Write then wait", cancel);
        CHECK(session.state == "Stopped" && session.ending && session.ending->code == "stopped" && session.ending->kept == 1);
        CHECK(session.detail == "Stopped. Completed edits are kept.");
    }
}

/// A model whose server is gone, or that breaks in some other way.
struct BrokenModel : ChatModel {
    bool unavailable = true;
    std::string name() const override { return "broken"; }
    ModelReply complete(const std::vector<ChatMessage>&, const std::vector<ToolSpec>&, const std::function<void(const std::string&)>&, const CancelToken&) override {
        if (unavailable) throw ModelUnavailable("The model server did not answer: Connection refused");
        throw std::runtime_error("Something else went wrong.");
    }
};

static void test_run_endings() {
    // The one table: every code maps, and an unknown one falls back to the state.
    for (const char* code : {"done", "question", "model_loop", "model_stuck", "step_limit", "time_limit", "model_dropped", "empty_reply", "blocked", "stopped", "model_unavailable", "failed"}) {
        const auto look = ending_style(code);
        CHECK(look && !look->glyph.empty() && !look->headline.empty() && !look->cause.empty());
        CHECK(look && (look->tone == "success" || look->tone == "warning" || look->tone == "accent" || look->tone == "neutral" || look->tone == "danger"));
    }
    CHECK(!ending_style("") && !ending_style("Completed") && !ending_style("unknown"));
    CHECK(ending_style("model_loop")->glyph == "↻" && ending_style("model_loop")->headline == "Model looped" && ending_style("model_loop")->tone == "warning");
    CHECK(ending_style("stopped")->tone == "neutral" && ending_style("model_unavailable")->tone == "danger" && ending_style("done")->tone == "success" && ending_style("question")->tone == "accent");
    CHECK(ending_hint("step_limit") == "Type /continue to resume this request with a fresh step budget, or send another message." && ending_hint("done").empty());
    CHECK(ending_hint("time_limit", false) == "Continue resumes this request with a fresh step budget, or send another message.");

    Sandbox box;
    SessionStore store(box.home);
    const auto never = [](const ApprovalRequest&) { return false; };

    // done
    Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
    {
        ScriptedModel model;
        model.replies = {say("Hello.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Say hello");
        CHECK(session.state == "Completed" && session.ending && session.ending->code == "done" && session.ending->kept == 0);
    }
    // question
    {
        ScriptedModel model;
        model.replies = {call("ask_user", {{"question", "Which colour?"}})};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Paint it");
        CHECK(session.state == "Needs your answer" && session.ending && session.ending->code == "question");
    }
    // step_limit: a small limit reached after two writes pauses the request, Stopped, with both files kept.
    {
        ScriptedModel model;
        model.replies = {call("write_file", {{"path", "a.txt"}, {"content", "a\n"}}), call("write_file", {{"path", "b.txt"}, {"content", "b\n"}})};
        Agent agent(store, model, never, [](const AgentEvent&) {});
        agent.action_limit = 2;
        agent.run(session, "Write two files");
        CHECK(session.state == "Stopped" && session.ending && session.ending->code == "step_limit" && session.ending->kept == 2);
        CHECK(session.detail == "Mason paused after 2 steps, its limit for one request.");
        // Saved with the session.
        SessionStore reloaded(box.home);
        const auto saved = std::find_if(reloaded.sessions().begin(), reloaded.sessions().end(), [&](const Session& item) { return item.id == session.id; });
        CHECK(saved != reloaded.sessions().end() && saved->ending && saved->ending->code == "step_limit" && saved->ending->kept == 2);
    }
    // stopped: the user stops the request after a write; the write is kept.
    {
        ScriptedModel model;
        const CancelToken cancel = make_cancel();
        model.delay_ms = 300;
        model.on_request = [&](size_t number) { if (number == 2) cancel->store(true); };
        model.replies = {call("write_file", {{"path", "c.txt"}, {"content", "c\n"}}), say("never")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Write c", cancel);
        CHECK(session.state == "Stopped" && session.ending && session.ending->code == "stopped" && session.ending->kept == 1);
    }
    // model_unavailable and failed
    {
        BrokenModel model;
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Anything");
        CHECK(session.state == "Failed" && session.ending && session.ending->code == "model_unavailable" && session.ending->kept == 0);
        CHECK(session.detail.find("Connection refused") != std::string::npos);
        model.unavailable = false;
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Anything");
        CHECK(session.state == "Failed" && session.ending && session.ending->code == "failed" && session.detail == "Something else went wrong.");
    }
    // An ending is cleared when the next request starts: while it runs, there is none.
    {
        ScriptedModel model;
        bool cleared = false;
        model.on_request = [&](size_t) { cleared = !session.ending; };
        model.replies = {say("Fine.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Again");
        CHECK(cleared && session.ending && session.ending->code == "done");
    }
    // A session saved before endings existed has none, and keeps working.
    json old = to_json(session);
    old.erase("ending");
    CHECK(!session_from_json(old).ending);
}

/// Scenes for the Activity panel: the same checks as the Windows CodeScenes checks, with Linux's tool names and results.
static void test_scenes() {
    using namespace mason::scenes;
    Sandbox box;
    SessionStore store(box.home);
    const auto never = [](const ApprovalRequest&) { return false; };
    {
        // A read loop: R, R, R, R, skipped. One read scene of one file.
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        for (int i = 0; i < 5; i++) model.replies.push_back(call("read_file", {{"path", "calc.py"}}));
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Look at calc");
        const std::vector<Scene> loop = group(session.activities);
        CHECK(session.activities.size() == 5 && session.activities[4].state == "skipped");
        CHECK(loop.size() == 1 && loop[0] == (Scene{Kind::Read, 0, 5}) && label(loop[0], session.activities) == "Read 1 file");
        CHECK(request_start(session) == 0);
    }
    auto activity = [](const std::string& tool, const std::string& subject, const std::string& result = "", const std::string& state = "completed") {
        Activity item;
        item.tool = tool;
        item.subject = subject;
        item.result = result;
        item.state = state;
        return item;
    };
    const std::string test_run = "exit 1\nPASS auth.test.ts\nFAIL tests/upload.test.ts\n  ✕ returns 429 after the 10th upload (12 ms)\nTests:       1 failed, 41 passed, 42 total\n";
    const std::vector<Activity> mixed = {activity("read_file", "src/a.ts"), activity("search_files", "limit"), activity("read_file", "tests\\a.test.ts"),
                                         activity("edit_file", "./src/a.ts"), activity("write_file", "src/b.ts"), activity("run_shell", "npm test", test_run, "failed"),
                                         activity("check_page", "index.html"), activity("suggest_note", "x")};
    // Each call lands in exactly one scene, grouped by kind in order.
    const std::vector<Scene> scenes = group(mixed);
    std::vector<Kind> kinds;
    size_t total = 0;
    for (const Scene& scene : scenes) { kinds.push_back(scene.kind); total += scene.count; }
    CHECK(kinds == (std::vector<Kind>{Kind::Read, Kind::Edit, Kind::Command, Kind::Page, Kind::Other}) && total == mixed.size());
    // Labels count distinct files and name the command.
    CHECK(label(scenes[0], mixed) == "Read 2 files, searched 1 time" && label(scenes[1], mixed) == "Edited 2 files" && label(scenes[2], mixed) == "Ran npm test");
    CHECK(label(scenes[3], mixed) == "Checked the page" && label(scenes[4], mixed) == "suggest note");
    CHECK(label(Scene{Kind::Edit, 3, 1}, mixed) == "Edited a.ts");
    CHECK(label(Scene{Kind::Read, 1, 1}, mixed) == "Searched 1 time");
    // Paths are normalised for matching against changes; a search's query is not a path.
    CHECK(path_of(mixed[3]) == "src/a.ts" && path_of(mixed[2]) == "tests/a.test.ts" && !path_of(mixed[1]) && !path_of(mixed[5]));
    CHECK(normalize("/src/x.py") == "src/x.py" && normalize("./././a") == "a" && normalize(".github/ci.yml") == ".github/ci.yml");
    // Folders count the reads under each top folder.
    CHECK(folders(std::vector<Activity>(mixed.begin(), mixed.begin() + 3)) == (std::vector<std::pair<std::string, int>>{{"src/", 1}, {"tests/", 1}}));
    CHECK(folders(std::vector<Activity>(mixed.begin(), mixed.begin() + 5)) == (std::vector<std::pair<std::string, int>>{{"src/", 3}, {"tests/", 1}}));
    // A test run is read for exit code, counts and failing lines, not the summary line.
    const CommandSummary summary = command(mixed[5]);
    CHECK(summary.exit_code == 1 && summary.passed == 41 && summary.failed == 1 && !summary.truncated);
    CHECK(summary.failures == (std::vector<std::string>{"FAIL tests/upload.test.ts", "✕ returns 429 after the 10th upload (12 ms)"}));
    CHECK(!starts_with(summary.output, "exit") && starts_with(summary.output, "PASS auth.test.ts"));
    CHECK(command_failed(mixed[5]) && !command_failed(activity("run_shell", "true", "exit 0\n")));
    // dotnet test counts are read too.
    const CommandSummary dotnet = command(activity("run_shell", "dotnet test", "exit 1\n  Failed Mason.Tests.Upload [12 ms]\nFailed!  - Failed:     2, Passed:    41, Skipped:     0, Total:    43\n", "failed"));
    CHECK(dotnet.passed == 41 && dotnet.failed == 2 && dotnet.failures == (std::vector<std::string>{"Failed Mason.Tests.Upload [12 ms]"}));
    // pytest's summary line.
    const CommandSummary pytest = command(activity("run_shell", "pytest", "exit 1\nFAILED tests/test_cart.py::test_total - assert 3 == 4\n========= 1 failed, 12 passed in 0.31s =========\n", "failed"));
    CHECK(pytest.passed == 12 && pytest.failed == 1 && pytest.failures == (std::vector<std::string>{"FAILED tests/test_cart.py::test_total - assert 3 == 4"}));
    // Python unittest counts come from Ran and FAILED; a command label names the program, not its folder.
    const Activity unittest = activity("run_command", "'/usr/bin/python3' '-m' 'unittest' '-v'", "exit 1\ntest_a ... ok\nFAIL: test_b (t.T.test_b)\n\nRan 6 tests in 0.002s\n\nFAILED (failures=1, errors=1)\n", "failed");
    const CommandSummary py = command(unittest);
    CHECK(py.exit_code == 1 && py.passed == 4 && py.failed == 2 && std::find(py.failures.begin(), py.failures.end(), "FAIL: test_b (t.T.test_b)") != py.failures.end());
    CHECK(command_text(unittest) == "/usr/bin/python3 -m unittest -v");
    CHECK(label(Scene{Kind::Command, 0, 1}, {unittest}) == "Ran python3 -m unittest -v");
    CHECK(label(Scene{Kind::Command, 0, 1}, {activity("run_shell", "/opt/node/bin/npm run build")}) == "Ran npm run build");
    CHECK(label(Scene{Kind::Command, 0, 1}, {activity("run_command", "'git' 'commit' '-m' 'a message'")}) == "Ran git commit -m \"a message\"");
    CHECK(label(Scene{Kind::Command, 0, 1}, {activity("run_workflow", "verify")}) == "Ran workflow verify");
    CHECK(label(Scene{Kind::Command, 0, 2}, {unittest, unittest}) == "Ran 2 commands");
    // Long commands are clipped.
    CHECK(utf8_length(label(Scene{Kind::Command, 0, 1}, {activity("run_shell", "echo " + std::string(80, 'x'))})) == 4 + 48);
    // A clean run: exit 0, OK, no failures; a command that was declined has no exit code.
    const CommandSummary ok = command(activity("run_shell", "python -m unittest", "exit 0\n..\nRan 2 tests in 0.001s\n\nOK\n"));
    CHECK(ok.exit_code == 0 && ok.passed == 2 && !ok.failed && ok.failures.empty());
    CHECK(!command(activity("run_shell", "rm x", "The user declined this command.", "denied")).exit_code && failed(activity("run_shell", "rm x", "", "denied")));
    CHECK(!failed(activity("read_file", "a", "", "skipped")));
    CHECK(command(activity("run_shell", "make", "exit 0\nlots\n[Output clipped at 64 KiB.]")).truncated);
    // Long runs split so no scene grows without bound.
    std::vector<Activity> long_run;
    for (size_t i = 0; i < kMaxSceneLength + 5; i++) long_run.push_back(activity("read_file", "f" + std::to_string(i) + ".txt"));
    const std::vector<Scene> split_up = group(long_run);
    CHECK(split_up.size() == 2 && split_up[0].count == kMaxSceneLength && split_up[1].count == 5 && split_up[1].first == kMaxSceneLength);
    CHECK(group({}).empty());
    // Linux's tool names map to the kinds.
    CHECK(kind_of("write_file") == Kind::Edit && kind_of("apply_edits") == Kind::Edit && kind_of("search_files") == Kind::Read && kind_of("semantic_search") == Kind::Read);
    CHECK(kind_of("run_command") == Kind::Command && kind_of("start_terminal") == Kind::Command && kind_of("check_page") == Kind::Page && kind_of("browse_page") == Kind::Page && kind_of("computer") == Kind::Computer && kind_of("request_app_access") == Kind::Computer);
    CHECK(kind_of("ask_user") == Kind::Other && kind_of("enable_tools") == Kind::Other);
    // The latest request starts at its turn's first call.
    Session two;
    two.activities = mixed;
    two.turns.resize(2);
    two.turns[1].first_activity = 5;
    CHECK(request_start(two) == 5);
    two.turns[1].first_activity = 99;
    CHECK(request_start(two) == mixed.size());
}

/// Moments: what the shelf lists, where each "You asked" line sits in the feed, the end card's facts, and the session bar's chips.
static void test_moments() {
    using namespace mason::scenes;
    auto activity = [](const std::string& tool, const std::string& subject, const std::string& state = "completed") {
        Activity item;
        item.tool = tool;
        item.subject = subject;
        item.state = state;
        return item;
    };
    // Kept changes: later edits of a file replace its after side, and undone requests are left out.
    Session session;
    session.turns.resize(3);
    FileChange first{"src/app.py", std::string("a\n"), "b\n"};
    FileChange made{"notes.md", std::nullopt, "hi\n"};
    session.turns[0].changes = {first, made};
    FileChange again{"src/app.py", std::string("b\n"), "c\n"};
    session.turns[1].changes = {again};
    FileChange gone{"old.txt", std::string("x\n"), ""};
    gone.after_missing = true;
    session.turns[2].changes = {gone, FileChange{"undone.txt", std::nullopt, "u\n"}};
    session.turns[2].undone = true;
    std::vector<FileChange> kept = kept_changes(session);
    CHECK(kept.size() == 2 && kept[0].path == "src/app.py" && kept[0].before == std::string("a\n") && kept[0].after == "c\n" && kept[1].created());
    // Reads at the end of one request and the start of the next are two scenes, so each request's line sits between them.
    const std::vector<Activity> reads = {activity("read_file", "a.py"), activity("read_file", "b.py"), activity("read_file", "a.py"), activity("edit_file", "a.py")};
    CHECK(group(reads).size() == 2 && group(reads, {0, 2}) == (std::vector<Scene>{{Kind::Read, 0, 2}, {Kind::Read, 2, 1}, {Kind::Edit, 3, 1}}));
    CHECK(group(reads, {9}) == group(reads));

    // The session bar's chips: a published pull request, and background tasks still going.
    DeliveryDraft draft;
    CHECK(!delivery::pull_request(std::nullopt) && !delivery::pull_request(draft));
    draft.url = " https://github.com/o/r/pull/7 ";
    CHECK(delivery::pull_request(draft) == std::string("https://github.com/o/r/pull/7"));
    std::vector<std::pair<BackgroundTask, TaskStatus>> tasks(4);
    tasks[0].second.state = "Running";
    tasks[1].second.state = "Waiting for approval";
    tasks[2].second.state = "Completed";
    tasks[3].second.state = "Failed";
    CHECK(background::active_count(tasks) == 2 && background::chip_label(2) == "2 background" && background::chip_label(0).empty());
    CHECK(background::active_count({}) == 0);
}

/// Full access and "Allow all commands this session" (docs/design/access.md, boards A–C).
static void test_full_access() {
    using access_tools::Level;
    Sandbox box;
    SessionStore store(box.home);
    const Workspace workspace(box.project.string());
    // The fifth level: its words, the cycle, /access full, the stored word, and what the model is told.
    Session session = store.create(workspace.root());
    access_tools::start(session, box.home);
    CHECK(access_tools::level_from("full") == Level::Full && access_tools::level_from("Full access") == Level::Full && access_tools::level_from("FULL") == Level::Full);
    CHECK(std::string(access_tools::choice(Level::Full).name) == "Full access" && std::string(access_tools::choice(Level::Full).detail) == "Edits, runs any command and opens any site without asking.");
    CHECK(access_tools::command("full", session, box.home).rfind("Full access · Allowed by Full access\n", 0) == 0);
    CHECK(!session.ask_only && session.permission == Permission::FullAccess && access_tools::level_of(session) == Level::Full && auto_or_full(session.permission));
    CHECK(permission_key(Permission::FullAccess) == "full" && permission_from_key("full") == Permission::FullAccess);
    CHECK(session_from_json(to_json(session)).permission == Permission::FullAccess);
    CHECK(access_tools::prompt_line(session).rfind("Access level: Full access. Edits, runs any command and opens any site without asking. ", 0) == 0);
    CHECK(network_settings::web(session, box.home));
    // It asks once per computer: the confirmation is a file in the settings folder.
    CHECK(!access_tools::full_access_confirmed(box.home));
    access_tools::confirm_full_access(box.home);
    CHECK(access_tools::full_access_confirmed(box.home) && fs::exists(box.home / "full-access-confirmed"));
    // request_access never offers it.
    {
        Session planning = store.create(workspace.root());
        access_tools::apply(planning, Level::Plan);
        ScriptedModel needs;
        needs.replies = {call("request_access", {{"reason", "Edit it."}}), say("Not reached.")};
        Agent(store, needs, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(planning, "Edit it");
        CHECK(planning.ask && planning.ask->access());
        for (const asks::Row& row : asks::rows(*planning.ask)) CHECK(row.answer.find("Full") == std::string::npos);
    }

    // At Full access edits and commands are answered without asking, and the steps say so.
    int asked = 0;
    ScriptedModel model;
    model.replies = {call("edit_file", {{"path", "calc.py"}, {"old_text", "return a - b"}, {"new_text", "return a + b"}}), call("run_shell", {{"command", "echo hello"}}), say("Done.")};
    Agent(store, model, [&](const ApprovalRequest&) { asked++; return false; }, [](const AgentEvent&) {}).run(session, "Fix add");
    CHECK(asked == 0 && box.read("calc.py") == "def add(a, b):\n    return a + b\n");
    CHECK(session.activities.size() == 2 && session.activities[1].state == "completed" && session.activities[1].result.find("hello") != std::string::npos);
    CHECK(ends_with(session.activities[1].subject, " · Allowed by Full access"));
    // A saved deny rule still refuses first.
    ApprovalRules(store.home(), session.workspace).add("run_shell", "echo hello", false);
    ScriptedModel denied;
    denied.replies = {call("run_shell", {{"command", "echo hello"}}), say("Refused.")};
    Agent(store, denied, [&](const ApprovalRequest&) { asked++; return true; }, [](const AgentEvent&) {}).run(session, "Again");
    CHECK(asked == 0 && session.activities.back().state == "denied");
    // A fork drops it to Ask before changes; a background run would start at Auto.
    const SessionFork forked = transfer::fork(session, store, 0, false);
    CHECK(forked.session.permission == Permission::ReviewEdits);

    // "Allow all commands this session": commands only, in memory, deny rules still win, cleared by Plan.
    Session asking = store.create(workspace.root());
    access_tools::start(asking, box.home);
    CHECK(!access_tools::commands_allowed(asking.id));
    access_tools::set_commands_allowed(asking.id, true);
    CHECK(access_tools::commands_allowed(asking.id) && !access_tools::commands_allowed(session.id));
    CHECK(access_tools::status(asking, box.home).find(" · Commands allowed · ") != std::string::npos);
    std::vector<ApprovalRequest> seen;
    ScriptedModel allowed;
    allowed.replies = {call("run_shell", {{"command", "echo again"}}), call("write_file", {{"path", "made.txt"}, {"content", "x\n"}}), call("run_shell", {{"command", "echo hello"}}), say("Done.")};
    Agent(store, allowed, [&](const ApprovalRequest& request) { seen.push_back(request); return true; }, [](const AgentEvent&) {}).run(asking, "Run things");
    // The command ran unasked; the edit still asked (Ask before changes); the denied command was refused.
    CHECK(seen.size() == 1 && seen[0].tool == "write_file");
    CHECK(asking.activities.size() == 3 && asking.activities[0].state == "completed" && ends_with(asking.activities[0].subject, " · Allowed for this session"));
    CHECK(asking.activities[2].state == "denied");
    // /access ask-commands clears it, and so does picking Plan.
    CHECK(access_tools::command("ask-commands", asking, box.home).rfind("Commands ask again in this session.", 0) == 0 && !access_tools::commands_allowed(asking.id));
    access_tools::set_commands_allowed(asking.id, true);
    access_tools::apply(asking, Level::Plan);
    CHECK(!access_tools::commands_allowed(asking.id));
}

static void test_access_and_tools() {
    Sandbox box;
    SessionStore store(box.home);
    const Workspace workspace(box.project.string());
    Session session = store.create(workspace.root(), Permission::Auto);
    // The level and Internet: the chip's label, and /access as text with the level first (docs/design/access.md).
    CHECK(access_tools::label(session, box.home) == "Auto · All ask");
    const std::string shown = access_tools::command("", session, box.home);
    CHECK(shown.rfind("Auto · All ask\nEdits and runs commands in a sandbox limited to this project.\n", 0) == 0);
    CHECK(shown.find("\n  Level     ○ plan   ○ ask   ○ edits   ● auto   ○ full\n") != std::string::npos);
    CHECK(shown.find("\n  Internet  ○ off    ○ web asks   ● all ask\n") != std::string::npos);
    CHECK(shown.find("\n  Review changes when done: on · Also commit after each run: off\n") != std::string::npos);
    CHECK(shown.find("\n  Shell     " + shell::path() + "\n") != std::string::npos);
    CHECK(ends_with(shown, "\n/access plan|ask|edits|auto|full · /access internet off|web|all · /changes review|keep"));
    // Plan is ask-only and leaves the permission as it was; look is the old word for it.
    CHECK(access_tools::command("plan", session, box.home) == "Plan · All ask\nReads and answers. Changes nothing, runs nothing.");
    CHECK(session.ask_only && session.permission == Permission::Auto && access_tools::level_of(session) == access_tools::Level::Plan);
    access_tools::command("EDITS", session, box.home);
    CHECK(!session.ask_only && session.permission == Permission::WorkspaceEdits && access_tools::label(session, box.home) == "Edit files · All ask");
    access_tools::command("look", session, box.home);
    CHECK(session.ask_only && session.permission == Permission::WorkspaceEdits && access_tools::label(session, box.home) == "Plan · All ask");
    CHECK(access_tools::command("ask", session, box.home) == "Ask before changes · All ask\nYou OK each edit and each command.");
    CHECK(!session.ask_only && session.permission == Permission::ReviewEdits);
    CHECK_THROWS(access_tools::command("ask now", session, box.home));
    {
        // The level mapping: Plan is ask-only; the rest are build with a permission; read-only build shows as Plan.
        using access_tools::Level;
        Session mapped = session;
        mapped.ask_only = false;
        mapped.permission = Permission::ReadOnly;
        CHECK(access_tools::level_of(mapped) == Level::Plan && access_tools::changes_index(mapped) == 0);
        access_tools::apply(mapped, Level::Edits);
        CHECK(!mapped.ask_only && mapped.permission == Permission::WorkspaceEdits && access_tools::level_of(mapped) == Level::Edits);
        access_tools::apply(mapped, Level::Auto);
        CHECK(mapped.permission == Permission::Auto && access_tools::level_of(mapped) == Level::Auto);
        access_tools::apply(mapped, Level::Plan);
        CHECK(mapped.ask_only && mapped.permission == Permission::Auto);
        access_tools::apply(mapped, Level::Ask);
        CHECK(!mapped.ask_only && mapped.permission == Permission::ReviewEdits && access_tools::level_of(mapped) == Level::Ask);
        // Shift+Tab: Plan → Ask before changes → Edit files → Auto → Full access → Plan.
        CHECK(access_tools::next(Level::Plan) == Level::Ask && access_tools::next(Level::Ask) == Level::Edits && access_tools::next(Level::Edits) == Level::Auto &&
              access_tools::next(Level::Auto) == Level::Full && access_tools::next(Level::Full) == Level::Plan);
        CHECK(access_tools::level_from("look") == Level::Plan && access_tools::level_from(" Plan ") == Level::Plan && access_tools::level_from("edits") == Level::Edits &&
              !access_tools::level_from("everything"));
        CHECK(std::string(access_tools::choice(Level::Ask).name) == "Ask before changes" && std::string(access_tools::choice(Level::Edits).detail) == "Edits land; asks before running commands.");
        // A new session: Ask before changes, with the switch from Settings (on unless Settings says keep).
        Session started = store.create(workspace.root(), Permission::Auto);
        access_tools::start(started, box.home);
        CHECK(access_tools::level_of(started) == Level::Ask && started.changes_mode == "review" && access_tools::review_when_done(started, box.home));
        keep::save_defaults(box.home, {keep::Mode::Keep, false});
        Session kept = store.create(workspace.root());
        access_tools::start(kept, box.home);
        CHECK(access_tools::level_of(kept) == Level::Ask && kept.changes_mode == "keep" && !access_tools::review_when_done(kept, box.home));
        keep::save_defaults(box.home, {keep::Mode::Review, false});
    }
    {
        // What the model is told (docs/design/access.md): the level in the words the user sees, never the old modes.
        const auto old_words = [](const std::string& text) {
            return text.find("Build mode") != std::string::npos || text.find("Ask mode") != std::string::npos || text.find("read-only mode") != std::string::npos || text.find("session is read-only") != std::string::npos ||
                   text.find("write permission") != std::string::npos || text.find("Agent mode") != std::string::npos;
        };
        Session asking = store.create(workspace.root(), Permission::Auto);
        access_tools::apply(asking, access_tools::Level::Ask);
        ScriptedModel told;
        told.replies = {say("Hello.")};
        Agent(store, told, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(asking, "Hello");
        const std::string prompt = told.seen.at(0).at(0).content;
        CHECK(prompt.find("Access level: Ask before changes. You OK each edit and each command. The user sets it with the access chip under the message box "
                          "(Plan, Ask before changes, Edit files, Auto, Full access; Shift+Tab switches), or /access in the terminal. You cannot change it.") != std::string::npos);
        CHECK(!old_words(prompt));
        CHECK(access_tools::prompt_line(asking).rfind("Access level: Ask before changes. ", 0) == 0);

        Session planning = store.create(workspace.root(), Permission::Auto);
        access_tools::apply(planning, access_tools::Level::Plan);
        ScriptedModel planned;
        planned.replies = {call("write_file", {{"path", "plan.txt"}, {"content", "x"}}), call("run_shell", {{"command", "true"}}), say("Pick Ask before changes.")};
        Agent(store, planned, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(planning, "Write plan.txt");
        const std::string plan_prompt = planned.seen.at(0).at(0).content;
        CHECK(plan_prompt.find("Access level: Plan. Reads and answers. Changes nothing, runs nothing.") != std::string::npos && !old_words(plan_prompt));
        // At Plan the prompt says to ask with request_access (docs/design/asks.md §2); other levels do not mention it.
        CHECK(plan_prompt.find("If the request needs changes, call request_access with the reason.") != std::string::npos);
        CHECK(prompt.find("request_access") == std::string::npos);
        CHECK(!fs::exists(box.project / "plan.txt") && planning.activities.size() == 2);
        // A refusal names the level and request_access.
        CHECK(planning.activities[0].state == "failed" && planning.activities[0].result.find(access_tools::kPlanWrites) != std::string::npos &&
              planning.activities[0].result.find("Plan doesn't change files. If the request needs changes, call request_access with the reason.") != std::string::npos && !old_words(planning.activities[0].result));
        CHECK(planning.activities[1].state == "failed" && planning.activities[1].result.find("Plan doesn't run commands. If the request needs changes, call request_access with the reason.") != std::string::npos);

        // request_access is offered only at Plan, and stops the run like ask_user with an access ask on the session.
        const auto offers = [](const ScriptedModel& model, const char* name) {
            return !model.seen_tools.empty() && std::find(model.seen_tools[0].begin(), model.seen_tools[0].end(), name) != model.seen_tools[0].end();
        };
        CHECK(offers(planned, "request_access") && !offers(told, "request_access") && offers(told, "ask_user"));
        Session wanting = store.create(workspace.root(), Permission::Auto);
        access_tools::apply(wanting, access_tools::Level::Plan);
        ScriptedModel needs;
        needs.replies = {call("request_access", {{"reason", ""}}), call("request_access", {{"reason", "Add a Save button to index.html."}}), say("Not reached.")};
        Agent(store, needs, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(wanting, "Add a Save button");
        CHECK(wanting.activities.size() == 2 && wanting.activities[0].state == "failed" && wanting.activities[1].state == "completed");
        CHECK(wanting.state == "Needs your answer" && wanting.ending && wanting.ending->code == "question" && needs.seen.size() == 2);
        CHECK(wanting.turns.back().answer == "Add a Save button to index.html.");
        CHECK(wanting.ask && wanting.ask->access() && wanting.ask->text == "Add a Save button to index.html.");
        // Saved with the session, so it survives a restart.
        const Session reread = session_from_json(to_json(wanting));
        CHECK(reread.ask && reread.ask->access() && reread.ask->text == wanting.ask->text);
        // Choosing Edit files sets the level and continues; the next message clears the ask.
        const std::optional<asks::Picked> picked = asks::pick(*wanting.ask, 1);
        CHECK(picked && picked->level == access_tools::Level::Edits && picked->message == "Access is now Edit files. Go ahead.");
        access_tools::apply(wanting, *picked->level);
        ScriptedModel goes;
        goes.replies = {say("Done.")};
        Agent(store, goes, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(wanting, picked->message);
        CHECK(!wanting.ask && access_tools::level_of(wanting) == access_tools::Level::Edits && !offers(goes, "request_access"));
        // Called above Plan it is a response error, not an ask.
        ScriptedModel above;
        above.replies = {call("request_access", {{"reason", "Edit it."}}), say("Fine.")};
        Agent(store, above, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(wanting, "Edit it");
        CHECK(!wanting.ask && wanting.state == "Completed");
    }
    access_tools::command("internet off", session, box.home);
    CHECK(session.network == "off" && access_tools::label(session, box.home) == "Ask before changes · Offline");
    access_tools::command("internet all", session, box.home);
    CHECK(session.network == "ask" && access_tools::label(session, box.home) == "Ask before changes · All ask");
    access_tools::command("internet web", session, box.home);
    CHECK(session.network == "web" && access_tools::internet_index(session, box.home) == 1);
    CHECK(network_settings::web(session, box.home) && !network_settings::asks(session, box.home));
    // The effective mode: the session's own choice, which holds over the computer's setting, or else the computer's.
    network_settings::command("off", box.home);
    CHECK(access_tools::internet_index(session, box.home) == 1 && network_settings::web(session, box.home));
    session.network.clear();
    CHECK(access_tools::internet_index(session, box.home) == 0 && !network_settings::web(session, box.home));
    network_settings::command("default", box.home);
    CHECK_THROWS(access_tools::command("everything", session, box.home));
    CHECK_THROWS(access_tools::command("internet maybe", session, box.home));
    CHECK_THROWS(access_tools::command("internet", session, box.home));

    // The Tools rows: built-in groups, then skills, then connectors.
    skills::create(workspace, "release", "Release steps");
    session.permission = Permission::Auto;
    session.ask_only = false;
    std::vector<access_tools::ToolRow> rows = access_tools::tool_rows(session, box.home);
    const access_tools::ToolRow* files = access_tools::find_row(rows, "files");
    const access_tools::ToolRow* commands = access_tools::find_row(rows, "Run Commands");
    const access_tools::ToolRow* web_row = access_tools::find_row(rows, "web");
    CHECK(files && files->name == "Files and search" && files->detail == "Read, list and search this project" && files->on && !files->always_on);
    CHECK(commands && commands->id == "commands" && commands->detail == "Runs in the sandbox" && !commands->locked);
    CHECK(commands && std::find(commands->tools.begin(), commands->tools.end(), "run_workflow") != commands->tools.end() && std::find(commands->tools.begin(), commands->tools.end(), "start_terminal") != commands->tools.end());
    CHECK(files && std::find(files->tools.begin(), files->tools.end(), "run_shell") == files->tools.end());
    CHECK(web_row && web_row->name == "Web search and pages" && web_row->detail == "Asks before each new site");
    CHECK(access_tools::find_row(rows, "browser") && access_tools::find_row(rows, "browser")->name == "Browser preview");
    CHECK(access_tools::find_row(rows, "computer") && access_tools::find_row(rows, "computer")->name == "Computer use" && !access_tools::find_row(rows, "desktop"));
    const access_tools::ToolRow* skill = access_tools::find_row(rows, "RELEASE");
    CHECK(skill && skill->kind == access_tools::ToolRow::Kind::Skill && skill->detail == "Project skill" && skill->on);
    const int all_on = access_tools::tools_on(rows);
    CHECK(all_on == static_cast<int>(rows.size()));
    // Locked rows: shown off, the stored switch unchanged.
    session.permission = Permission::ReadOnly;
    session.ask_only = true;
    session.network = "off";
    rows = access_tools::tool_rows(session, box.home);
    CHECK(access_tools::find_row(rows, "commands")->locked && access_tools::find_row(rows, "commands")->detail == "Off in Plan" && access_tools::find_row(rows, "commands")->on);
    CHECK(access_tools::find_row(rows, "web")->locked && access_tools::find_row(rows, "web")->detail == "Off while Internet is off");
    CHECK(access_tools::tools_on(rows) == all_on - 2);
    CHECK(policies::disabled_tools(box.home, workspace.root()).empty());
    session.permission = Permission::Auto;
    session.ask_only = false;
    session.network.clear();

    // /tools on|off by short id or display name, case-insensitive.
    CHECK(access_tools::tools_command("off Web search and pages", session, box.home).text == "Web search and pages is off in this project.");
    const std::vector<std::string> off = policies::disabled_tools(box.home, workspace.root());
    CHECK(std::find(off.begin(), off.end(), "web_fetch") != off.end() && std::find(off.begin(), off.end(), "web_search") != off.end());
    CHECK(!access_tools::find_row(access_tools::tool_rows(session, box.home), "web")->on);
    access_tools::tools_command("on WEB", session, box.home);
    CHECK(policies::disabled_tools(box.home, workspace.root()).empty());
    access_tools::tools_command("off release", session, box.home);
    CHECK(policies::disabled_skills(box.home, workspace.root()) == std::vector<std::string>{"release"});
    CHECK(access_tools::tools_command("off read_file", session, box.home).text == "read_file is off in this project.");
    access_tools::tools_command("on read_file", session, box.home);
    CHECK_THROWS(access_tools::tools_command("off nothing-like-it", session, box.home));
    CHECK_THROWS(access_tools::tools_command("off", session, box.home));
    McpServer server;
    server.name = "wiki";
    server.endpoint = "http://127.0.0.1:8088/mcp";
    server.tools = {"search", "read"};
    McpServer away;
    away.name = "handbook";
    away.endpoint = "https://Docs.example.com/mcp";
    away.tools = {"search"};
    mcp::save({server, away}, box.home);
    rows = access_tools::tool_rows(session, box.home);
    CHECK(access_tools::find_row(rows, "wiki") && access_tools::find_row(rows, "wiki")->detail == "HTTP on this computer · 2 tools");
    CHECK(access_tools::find_row(rows, "handbook") && access_tools::find_row(rows, "handbook")->detail == "HTTPS on docs.example.com · 1 tool");
    access_tools::tools_command("off wiki", session, box.home);
    CHECK(!mcp::all(box.home)[0].enabled);
    // /tools as text, and /tools add.
    const std::string listed = access_tools::tools_command("", session, box.home).text;
    CHECK(listed.rfind("What Mason can use · in this project · ", 0) == 0);
    CHECK(listed.find("\nBUILT IN\n  ● files ") != std::string::npos && listed.find("\nSKILLS\n  ○ release ") != std::string::npos);
    CHECK(listed.find("\nCONNECTORS · MCP\n  ○ wiki ") != std::string::npos);
    CHECK(ends_with(listed, "\n/tools on NAME · /tools off NAME · /tools add"));
    Session empty_project = session;
    mcp::save({}, box.home);
    CHECK(access_tools::tools_command("", empty_project, box.home).text.find("\nCONNECTORS · MCP\n  None yet") != std::string::npos);
    const std::string adding = access_tools::tools_command("add", session, box.home).text;
    for (const char* kind : {"skill", "connector", "extension", "language"}) CHECK(adding.find(std::string("/tools add ") + kind) != std::string::npos);
    const access_tools::ToolsSaid connector = access_tools::tools_command("add Connector files /usr/bin/server --stdio", session, box.home);
    CHECK(connector.add == "connector" && connector.add_rest == "files /usr/bin/server --stdio" && connector.text.empty());
    CHECK_THROWS(access_tools::tools_command("add gadget", session, box.home));
    CHECK(access_tools::status(session, box.home).rfind("Auto · All ask · Tools ", 0) == 0);
}

// The CLI's daily checks run beside the prompt. They used to be detached threads, still inside libcurl when /exit
// returned from main, where curl_global_cleanup and the TLS library's exit handlers pulled the ground from under them
// (an abort or a segfault on leaving, most often after a short session). Now they are stopped and joined on the way out.
static void test_stoppable_checks() {
    Sandbox box;
    const CancelToken stopped = make_cancel();
    stopped->store(true);
    // A stopped check asks nobody, records nothing, and so asks again at the next start.
    int asked = 0;
    const updates::State before = updates::check(box.home, false, 1'900'000'000, [&asked] { asked++; return std::string("{}"); }, nullptr, stopped);
    CHECK(asked == 0 && before.checked_at == 0 && !fs::exists(box.home / "update-check.json"));
    CHECK(updates::due(updates::load(box.home), 1'900'000'000));
    const llama::CheckState runtime = llama::check(box.home, false, 1'900'000'000, [&asked] { asked++; return std::optional<llama::Release>(); }, stopped);
    CHECK(asked == 0 && runtime.checked_at == 0 && !fs::exists(box.home / "runtime-check.json"));
    // The real fetch gives up before it opens a connection.
    bool gave_up = false;
    try { updates::fetch(stopped); } catch (const Cancelled&) { gave_up = true; } catch (const std::exception&) {}
    CHECK(gave_up);
    // An unstopped check still runs and records as before.
    updates::check(box.home, false, 1'900'000'000, [&asked] { asked++; return std::string(R"({"tag_name": "v99.0.0"})"); }, nullptr, make_cancel());
    CHECK(asked == 1 && updates::load(box.home).checked_at == 1'900'000'000);

    // stop() sets the token and waits for every job, however long it would otherwise have run.
    std::atomic<int> saw_stop{0};
    const auto started = std::chrono::steady_clock::now();
    {
        StoppableThreads checks;
        for (int i = 0; i < 2; i++) {
            checks.start([&saw_stop](const CancelToken& stop) {
                for (int waited = 0; waited < 3000 && !is_cancelled(stop); waited++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
                if (is_cancelled(stop)) saw_stop++;
            });
        }
        checks.start([](const CancelToken&) { throw Error("a failing check does not end the process"); });
        std::this_thread::sleep_for(std::chrono::milliseconds(30));
        checks.stop();
        CHECK(saw_stop == 2);
        checks.stop();
    }
    CHECK(std::chrono::steady_clock::now() - started < std::chrono::seconds(5));
    // Leaving the scope without stop() stops and joins too, so an error that ends the prompt is no different.
    std::atomic<bool> finished{false};
    {
        StoppableThreads checks;
        checks.start([&finished](const CancelToken& stop) {
            while (!is_cancelled(stop)) std::this_thread::sleep_for(std::chrono::milliseconds(5));
            finished = true;
        });
    }
    CHECK(finished);
}

static void test_update_notices() {
    Sandbox box;
    // The version comparison.
    CHECK(updates::newer("2.10.0", "2.9.0") && !updates::newer("2.9.0", "2.10.0"));
    CHECK(updates::parse("2.9.0") == updates::parse("v2.9.0") && !updates::newer("v2.9.0", "2.9.0") && !updates::newer("2.9.0", "v2.9.0"));
    CHECK(updates::newer("2.9.1", "2.9.0") && updates::newer("v3.0.0", "2.99.99"));
    CHECK(updates::parse("2.9") == updates::parse("2.9.0") && updates::parse("3") == updates::parse("v3.0.0") && updates::newer("2.10", "2.9.5") && !updates::newer("2.9", "2.9.0"));
    for (const char* junk : {"", "junk", "2.9.0.1", "2.", ".9", "2.x.0", "v", "2..0", "-1.0.0", "2.10.0-beta"}) CHECK(!updates::newer(junk, "2.9.0") && !updates::parse(junk));
    CHECK(!updates::newer("9.9.9", "junk"));
    CHECK(updates::parse(updates::current()).has_value());
    // GitHub's answer.
    const auto release = updates::read_release(R"({"tag_name": "v2.10.0", "html_url": "https://github.com/afj176/mason-agent/releases/tag/v2.10.0", "body": "Notes"})");
    CHECK(release && release->first == "2.10.0" && release->second == "https://github.com/afj176/mason-agent/releases/tag/v2.10.0");
    CHECK(!updates::read_release(R"({"tag_name": "nightly"})") && !updates::read_release("not json") && !updates::read_release("[]"));
    CHECK(updates::read_release(R"({"tag_name": "3.0.0", "html_url": "https://elsewhere.example/x"})")->second == "https://github.com/afj176/mason-agent/releases/tag/3.0.0");

    // The 24-hour throttle, with the cache file.
    int asked = 0;
    auto github = [&asked] { asked++; return std::string(R"({"tag_name": "v99.0.0", "html_url": "https://github.com/afj176/mason-agent/releases/tag/v99.0.0"})"); };
    const std::time_t now = 1'900'000'000;
    CHECK(updates::load(box.home).enabled && updates::due(updates::load(box.home), now));
    updates::State first = updates::check(box.home, false, now, github);
    CHECK(asked == 1 && first.latest == "99.0.0" && first.checked_at == now);
    CHECK(fs::exists(box.home / "update-check.json"));
    const updates::State saved = updates::load(box.home);
    CHECK(saved.latest == "99.0.0" && saved.url == "https://github.com/afj176/mason-agent/releases/tag/v99.0.0" && saved.checked_at == now && saved.enabled);
    updates::check(box.home, false, now + 3600, github);
    updates::check(box.home, false, now + updates::kInterval - 1, github);
    CHECK(asked == 1);
    updates::check(box.home, false, now + updates::kInterval, github);
    CHECK(asked == 2 && updates::load(box.home).checked_at == now + updates::kInterval);
    updates::check(box.home, true, now + updates::kInterval + 5, github);
    CHECK(asked == 3);
    // A failure is silent and still counts as the day's check; what was known is kept.
    std::string problem;
    const updates::State failed = updates::check(box.home, false, now + 3 * updates::kInterval, [&asked]() -> std::string { asked++; throw Error("offline"); }, &problem);
    CHECK(asked == 4 && problem == "offline" && failed.latest == "99.0.0" && updates::load(box.home).checked_at == now + 3 * updates::kInterval);
    updates::check(box.home, false, now + 3 * updates::kInterval + 60, github);
    CHECK(asked == 4);
    // The notice, dismissed for that version only.
    CHECK(updates::notice(updates::load(box.home), true) == "99.0.0");
    updates::dismiss("99.0.0", box.home);
    CHECK(updates::notice(updates::load(box.home), true).empty() && updates::notice(updates::load(box.home), false) == "99.0.0");
    updates::State later = updates::load(box.home);
    later.latest = "99.0.1";
    CHECK(updates::notice(later, true) == "99.0.1");
    later.latest = updates::current();
    CHECK(updates::notice(later, false).empty());
    // Off: no request at all, even when asked to check now.
    CHECK(updates::command("off", box.home, github).rfind("Update checks are off.", 0) == 0);
    CHECK(!updates::load(box.home).enabled && updates::load(box.home).latest == "99.0.0");
    updates::check(box.home, true, now + 10 * updates::kInterval, github);
    CHECK(asked == 4 && updates::notice(updates::load(box.home), false).empty());
    CHECK(updates::command("", box.home, github) == "Update checks are off. /update on switches them back on." && asked == 4);
    CHECK(updates::command("on", box.home, github).find(updates::kNote) != std::string::npos && updates::load(box.home).enabled);
    CHECK(updates::command("", box.home, github) == "Mason 99.0.0 is available: https://github.com/afj176/mason-agent/releases/tag/v99.0.0\n/update install downloads, verifies and installs it." && asked == 5);
    const std::string current_tag = "{\"tag_name\": \"v" + updates::current() + "\", \"html_url\": \"https://github.com/afj176/mason-agent/releases/latest\"}";
    CHECK(updates::command("", box.home, [&] { return current_tag; }) == "Mason " + updates::current() + " is the latest release.");
    CHECK(updates::command("", box.home, []() -> std::string { throw Error("timed out"); }) == "Mason could not reach GitHub: timed out");
}

/// A small HTTP server on 127.0.0.1 that answers each request with what `answer` says, one connection at a time.
struct FakeHttp {
    using Answer = std::function<std::pair<int, std::string>(const std::string& method, const std::string& path)>;
    int listener = -1, port = 0;
    std::atomic<bool> stopping{false};
    std::mutex lock;
    std::vector<std::string> seen;
    Answer answer;
    std::function<std::tuple<int, std::string, std::string>(const std::string& request)> raw;
    std::thread thread;
    explicit FakeHttp(Answer handler, std::function<std::tuple<int, std::string, std::string>(const std::string&)> whole = nullptr) : answer(std::move(handler)), raw(std::move(whole)) {
        listener = ::socket(AF_INET, SOCK_STREAM, 0);
        const int yes = 1;
        ::setsockopt(listener, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof yes);
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        ::bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof address);
        ::listen(listener, 16);
        socklen_t length = sizeof address;
        ::getsockname(listener, reinterpret_cast<sockaddr*>(&address), &length);
        port = ntohs(address.sin_port);
        thread = std::thread([this] {
            while (!stopping) {
                pollfd ready{listener, POLLIN, 0};
                if (::poll(&ready, 1, 50) <= 0) continue;
                const int client = ::accept(listener, nullptr, nullptr);
                if (client >= 0) serve(client);
            }
        });
    }
    void serve(int client) {
        std::string request;
        char buffer[4096];
        while (request.find("\r\n\r\n") == std::string::npos) {
            const ssize_t count = ::recv(client, buffer, sizeof buffer, 0);
            if (count <= 0) break;
            request.append(buffer, static_cast<size_t>(count));
        }
        const size_t head_end = request.find("\r\n\r\n");
        size_t length = 0;
        if (const size_t at = to_lower(request).find("content-length:"); at != std::string::npos && at < head_end) length = std::stoul(request.substr(at + 15));
        while (head_end != std::string::npos && request.size() < head_end + 4 + length) {
            const ssize_t count = ::recv(client, buffer, sizeof buffer, 0);
            if (count <= 0) break;
            request.append(buffer, static_cast<size_t>(count));
        }
        const std::vector<std::string> words = split(request.substr(0, request.find("\r\n")), ' ');
        const std::string method = words.size() > 0 ? words[0] : "", path = words.size() > 1 ? words[1] : "";
        {
            std::lock_guard<std::mutex> hold(lock);
            seen.push_back(method + " " + path);
        }
        // A raw handler sees the whole request (headers and body) and may add headers to the reply.
        int status = 200;
        std::string body, extra;
        if (raw) std::tie(status, body, extra) = raw(request);
        else std::tie(status, body) = answer(method, path);
        const std::string type = starts_with(body, "data:") ? "text/event-stream" : "application/json";
        const std::string reply = "HTTP/1.1 " + std::to_string(status) + " X\r\nContent-Type: " + type + "\r\nContent-Length: " + std::to_string(body.size()) + "\r\n" + extra + "Connection: close\r\n\r\n" + body;
        ::send(client, reply.data(), reply.size(), MSG_NOSIGNAL);
        ::close(client);
    }
    std::vector<std::string> requests() {
        std::lock_guard<std::mutex> hold(lock);
        return seen;
    }
    std::string url() const { return "http://127.0.0.1:" + std::to_string(port) + "/"; }
    ~FakeHttp() {
        stopping = true;
        thread.join();
        ::close(listener);
    }
};

/// A stand-in llama-server: it answers as a ready one does, or fails the way MASON_FAKE_SERVER says.
static fs::path fake_llama_server(const fs::path& base) {
    const fs::path fake = base / "fake" / "bin" / "llama-server";
    fs::create_directories(fake.parent_path());
    std::ofstream(fake) << R"py(#!/usr/bin/env python3
import sys, json, os, http.server
args = sys.argv
if '--list-devices' in args:
    if 'MASON_FAKE_DEVICES' not in os.environ: sys.exit(1)
    print('Available devices:\n' + os.environ['MASON_FAKE_DEVICES'], flush=True); sys.exit(0)
if '--help' in args: print(os.environ.get('MASON_FAKE_HELP', '-h')); sys.exit(0)
if 'MASON_FAKE_TRIES' in os.environ:
    open(os.environ['MASON_FAKE_TRIES'], 'a').write(' '.join(args[1:]) + '\n')
    name = os.path.basename(args[args.index('-m') + 1]); kinds = args[args.index('--spec-type') + 1] if '--spec-type' in args else ''
    if 'refuses-start' in name or 'refuses-guess' in name and kinds or '-layers' in name and 'draft-mtp' in kinds:
        print('ggml_vulkan: Device memory allocation of size 123 failed. ErrorOutOfDeviceMemory' if 'memory' in name else 'E srv load_model: failed to create MTP context', flush=True); sys.exit(1)
if 'MASON_FAKE_ARGS' in os.environ: open(os.environ['MASON_FAKE_ARGS'], 'w').write(' '.join(args[1:]))
port = int(args[args.index('--port') + 1]); alias = args[args.index('--alias') + 1]
mode = os.environ.get('MASON_FAKE_SERVER', 'ok')
if mode == 'arch':
    print("llama_model_load: error loading model architecture: unknown model architecture: 'qwen9'", flush=True); sys.exit(1)
if mode in ('reader', 'broken') and '--mmproj' in args:
    if mode == 'reader': print("E mtmd_get_memory_usage: error: load_hparams: unknown projector type: muse-glimmer-1.5", flush=True); import time; time.sleep(60)
    print("E srv load_model: failed to load multimodal model, 'mmproj.gguf'\nE srv server_run_i: exiting due to model loading error", flush=True); sys.exit(1)
if mode == 'memory':
    print("ggml_vulkan: Device memory allocation of size 123 failed. ErrorOutOfDeviceMemory", flush=True); sys.exit(1)
state = {'health': 0, 'chat': 0}
class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def reply(self, code, value):
        data = json.dumps(value).encode()
        self.send_response(code); self.send_header('Content-Type', 'application/json'); self.send_header('Content-Length', str(len(data))); self.end_headers(); self.wfile.write(data)
    def do_GET(self):
        if self.path == '/v1/models': self.reply(200, {'data': [{'id': alias}]})
        elif self.path == '/health':
            state['health'] += 1; self.reply(503 if state['health'] < 3 else 200, {'status': 'ok'})
        else: self.reply(404, {})
    def do_POST(self):
        self.rfile.read(int(self.headers.get('Content-Length', 0)))
        state['chat'] += 1
        if state['chat'] < 2: self.reply(503, {'error': {'message': 'Loading model'}})
        else: self.reply(200, {'choices': [{'message': {'content': 'OK'}}]})
http.server.HTTPServer(('127.0.0.1', port), Handler).serve_forever()
)py";
    fs::permissions(fake, fs::perms::owner_all);
    return fake;
}

/// In-app updates, llama.cpp notices and gating, and models that count as loaded only after a real reply.
static void test_updates_and_models() {
    Sandbox box;
    setenv("MASON_DATA_HOME", (box.base / "data").c_str(), 1);

    // ---- A: a release's files, pinned to this project's own downloads, with their checksums ----
    const std::string body = R"({"tag_name": "v2.14.0", "html_url": "https://github.com/afj176/mason-agent/releases/tag/v2.14.0",
        "body": "## Thread-first layout, keep automatically, faster reviews.\n\nMore below.",
        "assets": [
          {"name": "mason-agent-2.14.0-linux-amd64.tar.gz", "size": 64000000, "digest": "sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
           "browser_download_url": "https://github.com/afj176/mason-agent/releases/download/v2.14.0/mason-agent-2.14.0-linux-amd64.tar.gz"},
          {"name": "mason-agent_2.14.0_amd64.deb", "size": 50000000, "browser_download_url": "https://github.com/afj176/mason-agent/releases/download/v2.14.0/mason-agent_2.14.0_amd64.deb"},
          {"name": "SHA256SUMS.txt", "size": 400, "browser_download_url": "https://github.com/afj176/mason-agent/releases/download/v2.14.0/SHA256SUMS.txt"},
          {"name": "evil.tar.gz", "size": 10, "browser_download_url": "https://github.com/someone/else/releases/download/v2.14.0/evil.tar.gz"},
          {"name": "other.tar.gz", "size": 10, "browser_download_url": "https://github.com/afj176/mason-agent/releases/download/v2.13.0/other.tar.gz"},
          {"name": "plain.tar.gz", "size": 10, "browser_download_url": "http://github.com/afj176/mason-agent/releases/download/v2.14.0/plain.tar.gz"},
          {"name": "huge.tar.gz", "size": 9000000000, "browser_download_url": "https://github.com/afj176/mason-agent/releases/download/v2.14.0/huge.tar.gz"}]})";
    const auto release = updates::parse_release(body);
    CHECK(release && release->version == "2.14.0" && release->notes == "Thread-first layout, keep automatically, faster reviews." && release->assets.size() == 3);
    CHECK(release && release->assets[0].sha256 == std::string(64, 'a') && release->assets[1].sha256.empty());
    CHECK(updates::pinned("https://github.com/afj176/mason-agent/releases/download/v1.0.0/x.deb", "v1.0.0", "x.deb"));
    CHECK(!updates::pinned("https://github.com/afj176/mason-agent/releases/download/v1.0.0/../x.deb", "v1.0.0", "../x.deb") &&
          !updates::pinned("https://github.com.evil.example/afj176/mason-agent/releases/download/v1.0.0/x.deb", "v1.0.0", "x.deb") &&
          !updates::pinned("https://github.com/afj176/mason-agent/releases/download/v1.0.1/x.deb", "v1.0.0", "x.deb"));
    CHECK(updates::sum_for("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB  mason-agent_2.14.0_amd64.deb\n" + std::string(64, 'c') + " *other.txt\n", "mason-agent_2.14.0_amd64.deb") == std::string(64, 'b'));
    CHECK(updates::sum_for(std::string(64, 'c') + " *other.txt\n", "other.txt") == std::string(64, 'c') && updates::sum_for("junk", "other.txt").empty());
    // A release without notes leaves the body empty, and its page is always this project's.
    const auto bare = updates::parse_release(R"j({"tag_name": "2.15", "html_url": "javascript:alert(1)"})j");
    CHECK(bare && bare->version == "2.15" && bare->notes.empty() && bare->url == "https://github.com/afj176/mason-agent/releases/tag/2.15" && bare->assets.empty());
    // The cache keeps the notes and files, and the automatic setting.
    updates::State checked = updates::check(box.home, true, 1'900'000'000, [&] { return body; });
    CHECK(checked.notes == release->notes && checked.assets.size() == 3 && !checked.automatic);
    updates::set_automatic(true, box.home);
    const updates::State reloaded = updates::load(box.home);
    CHECK(reloaded.automatic && reloaded.assets.size() == 3 && reloaded.latest == "2.14.0");
    CHECK(updates::asset_for(reloaded, updates::Kind::Tarball)->name == "mason-agent-2.14.0-linux-amd64.tar.gz" && updates::asset_for(reloaded, updates::Kind::Deb)->name == "mason-agent_2.14.0_amd64.deb");
    CHECK(!updates::asset_for(reloaded, updates::Kind::None) && updates::downloaded(reloaded, updates::Kind::Tarball, box.home).empty());
    // Old downloads: what an installed or passed-by release left goes; a newer one waits to be installed. Links are
    // removed, never followed, and anything not named as a version is left alone.
    {
        const fs::path folder = updates::download_folder(box.home);
        for (const char* version : {"2.12.0", "2.13.0", "2.14.0"}) {
            fs::create_directories(folder / version);
            write_file_atomic(folder / version / "mason-agent.tar.gz", "bytes");
        }
        fs::create_directories(folder / "notes");
        fs::create_directories(box.base / "kept-outside");
        write_file_atomic(box.base / "kept-outside" / "keep.txt", "keep");
        fs::create_directory_symlink(box.base / "kept-outside", folder / "2.9.0");
        fs::create_directory_symlink(box.base / "kept-outside", folder / "2.12.0" / "elsewhere");
        CHECK(updates::prune(box.home, "2.13.0") == 3);
        CHECK(!fs::exists(folder / "2.12.0") && !fs::exists(folder / "2.13.0") && !fs::exists(fs::symlink_status(folder / "2.9.0")));
        CHECK(fs::exists(folder / "2.14.0" / "mason-agent.tar.gz") && fs::exists(folder / "notes") && fs::exists(box.base / "kept-outside" / "keep.txt"));
        CHECK(updates::prune(box.home, "2.14.0") == 1 && !fs::exists(folder / "2.14.0") && updates::prune(box.home, "2.14.0") == 0);
        CHECK(updates::prune(box.base / "no-such-home", "2.14.0") == 0);
        fs::remove_all(folder);
    }
    // Downloads only from the pinned file: anything else is refused before the network is used.
    updates::Asset foreign{"x.tar.gz", "https://example.com/x.tar.gz", std::string(64, 'a'), 10};
    CHECK_THROWS(updates::download(reloaded, foreign, box.home, nullptr, nullptr));
    // How this copy was installed.
    fs::create_directories(box.base / "prefix" / "bin");
    fs::create_directories(box.base / "prefix" / "share" / "mason-agent");
    CHECK(updates::install_kind("/usr/bin/mason-agent") == updates::Kind::Deb && updates::install_kind(box.base / "prefix" / "bin" / "mason-agent") == updates::Kind::Tarball);
    CHECK(updates::install_kind(box.base / "build" / "mason-agent") == updates::Kind::None && updates::prefix_of(box.base / "prefix" / "bin" / "mason-agent") == box.base / "prefix");
    CHECK(updates::relaunch_target(updates::Kind::Tarball, box.base / "prefix" / "bin" / "mason") == box.base / "prefix" / "bin" / "mason");

    // ---- B: llama.cpp builds by number, the user's own build first, and the newer release ----
    const fs::path managed = llama::managed_folder();
    auto fake_build = [&](const std::string& tag) {
        const fs::path server = managed / tag / "build" / "bin" / "llama-server";
        fs::create_directories(server.parent_path());
        std::ofstream(server) << "#!/bin/sh\n";
        fs::permissions(server, fs::perms::owner_all);
        return server;
    };
    fake_build("b999");
    fake_build("b10000");
    fake_build("b9999");
    const std::vector<fs::path> builds = llama::managed_builds();
    CHECK(builds.size() == 3 && builds[0].filename() == "b10000" && builds[1].filename() == "b9999" && builds[2].filename() == "b999");
    const std::string newest = llama::find();
    CHECK(llama::build_of(newest) == 10000 && llama::managed(newest) && llama::backend_of(newest) == "CPU");
    CHECK(llama::build_number("b7102") == 7102 && llama::build_number("b7102-2") == 7102 && llama::build_number("v1.0") == 0 && llama::build_number("b") == 0);
    const fs::path own = box.base / "own" / "llama-server";
    fs::create_directories(own.parent_path());
    std::ofstream(own) << "#!/bin/sh\n";
    fs::permissions(own, fs::perms::owner_all);
    Preferences preferences = Preferences::load();
    preferences.runtime = own.string();
    preferences.save();
    CHECK(llama::find() == own.string() && !llama::managed(own.string()) && llama::build_of(own.string()) == 0);
    preferences.runtime.clear();
    preferences.save();
    CHECK(llama::find() == newest);
    // GitHub's list: drafts and prereleases are skipped, the newest with this computer's file wins, and links are pinned.
    const std::string listing = R"([
      {"tag_name": "b10300", "prerelease": true, "assets": [{"name": "llama-b10300-bin-ubuntu-x64.tar.gz", "size": 5, "browser_download_url": "https://github.com/ggml-org/llama.cpp/releases/download/b10300/llama-b10300-bin-ubuntu-x64.tar.gz"}]},
      {"tag_name": "b10200", "assets": [{"name": "llama-b10200-bin-ubuntu-x64.tar.gz", "size": 5, "browser_download_url": "https://evil.example/llama-b10200-bin-ubuntu-x64.tar.gz"}]},
      {"tag_name": "b10100", "assets": [{"name": "llama-b10100-bin-ubuntu-x64.tar.gz", "size": 7, "digest": "sha256:)" + std::string(64, 'd') + R"(", "browser_download_url": "https://github.com/ggml-org/llama.cpp/releases/download/b10100/llama-b10100-bin-ubuntu-x64.tar.gz"}]},
      {"tag_name": "b9000", "assets": [{"name": "llama-b9000-bin-ubuntu-x64.tar.gz", "size": 5, "browser_download_url": "https://github.com/ggml-org/llama.cpp/releases/download/b9000/llama-b9000-bin-ubuntu-x64.tar.gz"}]}])";
    const auto picked = llama::parse_releases(listing, "bin-ubuntu-x64.tar.gz");
    CHECK(picked && picked->tag == "b10100" && picked->sha256 == std::string(64, 'd') && picked->size == 7 && picked->page == "https://github.com/ggml-org/llama.cpp/releases/tag/b10100");
    CHECK(!llama::parse_releases(listing, "bin-ubuntu-vulkan-x64.tar.gz") && !llama::parse_releases("junk", "x"));
    // Stable releases point to exactly one numbered build, even when GitHub labels it a prerelease.
    const std::string api = "https://api.github.com/repos/ggml-org/llama.cpp/releases/";
    const std::string downloads = "https://github.com/ggml-org/llama.cpp/releases/download/";
    const std::string pointer = downloads + "v1.1.1/nightly-tag.txt";
    const std::string name = "llama-b12977-bin-ubuntu-x64.tar.gz";
    json stable = {{"tag_name", "v1.1.1"}, {"assets", json::array({{
        {"name", "nightly-tag.txt"}, {"size", 7}, {"browser_download_url", pointer},
        {"digest", "sha256:309288df91dc128bd9512ef5e754a11c08f2adf3fc2b9dbd5da345f1a666b847"}}})}};
    json nightly = {{"tag_name", "b12977"}, {"prerelease", true}, {"assets", json::array({{
        {"name", name}, {"size", 23770604}, {"browser_download_url", downloads + "b12977/" + name},
        {"digest", "sha256:" + std::string(64, 'a')}}})}};
    auto resolve = [&](const std::string& text = "b12977\n", const std::string& suffix = "bin-ubuntu-x64.tar.gz") {
        return llama::resolve_release(suffix, [&](const std::string& url, int64_t size) {
            if (url == api + "latest" && size == 0) return stable.dump();
            if (url == pointer && size == 7) return text;
            if (url == api + "tags/b12977" && size == 0) return nightly.dump();
            CHECK(false);
            return std::string{};
        });
    };
    CHECK(resolve().asset == name);
    CHECK_THROWS(resolve("b12978\n"));
    CHECK_THROWS(resolve("b12977\n", "bin-ubuntu-vulkan-x64.tar.gz"));
    nightly["draft"] = true;
    CHECK_THROWS(resolve());
    nightly["draft"] = false;
    const auto original_build = nightly;
    nightly["tag_name"] = "b12978";
    nightly["assets"][0]["name"] = "llama-b12978-bin-ubuntu-x64.tar.gz";
    nightly["assets"][0]["browser_download_url"] = downloads + "b12978/llama-b12978-bin-ubuntu-x64.tar.gz";
    CHECK_THROWS(resolve());
    nightly = original_build;
    nightly["assets"][0]["digest"] = "sha256:bad";
    CHECK_THROWS(resolve());
    nightly = original_build;
    stable["assets"][0]["browser_download_url"] = "https://example.com/nightly-tag.txt";
    CHECK_THROWS(resolve());
    // A build that is too old for a model here: past the stable release, when that is no newer.
    nightly = original_build;
    stable["assets"][0]["browser_download_url"] = pointer;
    json past_build = {{"tag_name", "b13001"}, {"prerelease", true}, {"assets", json::array({{
        {"name", "llama-b13001-bin-ubuntu-x64.tar.gz"}, {"size", 9}, {"browser_download_url", downloads + "b13001/llama-b13001-bin-ubuntu-x64.tar.gz"}, {"digest", "sha256:" + std::string(64, 'b')}}})}};
    const json numbered = json::array({{{"tag_name", "b13002"}, {"prerelease", true}, {"assets", json::array()}}, past_build});
    int listed = 0;
    auto past = [&](int beyond) {
        return llama::resolve_release("bin-ubuntu-x64.tar.gz", [&](const std::string& url, int64_t) {
            if (url == api + "latest") return stable.dump();
            if (url == pointer) return std::string("b12977\n");
            if (url == api + "tags/b12977") return nightly.dump();
            CHECK(url == "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=10");
            listed++;
            return numbered.dump();
        }, beyond).tag;
    };
    CHECK(past(0) == "b12977" && past(12900) == "b12977" && listed == 0);
    CHECK(past(12977) == "b13001" && past(13001) == "b12977" && listed == 2);
    CHECK_THROWS(llama::require_newer(llama::Release{"b12977"}, 13001));
    // What a build is too old for is remembered until that build is replaced.
    llama::save_lack(box.home, newest, "/m/a.gguf");
    llama::save_lack(box.home, newest, "/m/b.gguf");
    llama::save_lack(box.home, newest, "/m/a.gguf");
    CHECK(llama::lacks(box.home, newest).size() == 2 && llama::beyond(box.home, newest) == llama::build_of(newest) && llama::load_check(box.home).checked_at == 0);
    CHECK(llama::lacks(box.home, own.string()).empty() && llama::beyond(box.home, own.string()) == 0 && llama::beyond(box.home, "") == 0);
    llama::check(box.home, false, 1'800'000'000, [&] { return picked; });
    CHECK(llama::lacks(box.home, newest).size() == 2);
    fs::last_write_time(newest, fs::last_write_time(newest) + std::chrono::hours(1));
    CHECK(llama::lacks(box.home, newest).empty());
    fs::remove(box.home / "runtime-check.json");
    // The daily check, cached beside update-check.json; only a managed build with a known number is ever outdated.
    int llama_asked = 0;
    const llama::CheckState runtime_state = llama::check(box.home, false, 1'900'000'000, [&] { llama_asked++; return picked; });
    llama::check(box.home, false, 1'900'000'000 + 3600, [&] { llama_asked++; return picked; });
    CHECK(llama_asked == 1 && fs::exists(box.home / "runtime-check.json") && llama::load_check(box.home).latest->tag == "b10100");
    CHECK(llama::update_for(newest, runtime_state)->tag == "b10100" && !llama::update_for(own.string(), runtime_state) && !llama::update_for("", runtime_state));
    CHECK(!llama::update_for((managed / "b10100" / "build" / "bin" / "llama-server").string(), runtime_state));

    // ---- C: what a build can load, from the bytes of its libllama ----
    const std::string table = std::string("\x7f" "ELF junk", 9) + std::string("llama\0qwen2\0gemma\0qwen3moe\0gemma3\0", 34);
    llama::Library library{table};
    CHECK(library.valid() && llama::loads(library, "gemma3") == true && llama::loads(library, "qwen3moe") == true);
    CHECK(llama::loads(library, "qwen3") == false && llama::loads(library, "qwen4next") == false && !llama::loads(library, ""));
    CHECK(!llama::loads(llama::Library{"just some bytes"}, "qwen4next").has_value());
    std::ofstream(fs::path(newest).parent_path() / "libllama.so", std::ios::binary) << table;
    CHECK(llama::library_path(newest).filename() == "libllama.so" && llama::read_library(newest).valid());
    CHECK(llama::library_path(own.string()) == fs::weakly_canonical(own));
    // Failures in plain words.
    std::string architecture;
    CHECK(load_failure("llama_model_load: error loading model architecture: unknown model architecture: 'qwen4next'\n", &architecture) ==
              "This llama.cpp can't run qwen4next models yet. Update llama.cpp and try again." && architecture == "qwen4next");
    CHECK(load_failure("ggml_vulkan: Device memory allocation failed\nErrorOutOfDeviceMemory\n") == "Not enough GPU memory");
    CHECK(load_failure("main: loading\nterminate called after throwing\n\n") == "llama.cpp stopped while loading: terminate called after throwing" && load_failure("").empty());
    CHECK(load_percent("llama_model_load: 62% loaded") == 62 && load_percent("load_tensors: loading") == -1 && load_percent("900%") == -1);

    // ---- D: a port is free only when nothing listens on it ----
    {
        FakeHttp anything([](const std::string&, const std::string&) { return std::make_pair(404, std::string("{}")); });
        CHECK(!port_free(anything.port));
    }

    // Loaded means ready: listed while loading, /health 503 then 200, then a warm-up that is retried on 503.
    {
        std::atomic<int> health{0}, chat{0};
        FakeHttp server([&](const std::string& method, const std::string& path) -> std::pair<int, std::string> {
            if (path == "/v1/models") return {200, R"({"data": [{"id": "mason-test"}]})"};
            if (path == "/health") return {++health < 3 ? 503 : 200, R"({"status": "loading model"})"};
            if (method == "POST" && path == "/v1/chat/completions") return {++chat < 2 ? 503 : 200, chat < 2 ? R"({"error": {"message": "Loading model"}})" : R"({"choices": [{"message": {"content": "OK"}}]})"};
            return {404, "{}"};
        });
        int warmed_at = -1;
        wait_until_ready({server.url(), "mason-test", ""}, std::chrono::steady_clock::now() + std::chrono::seconds(20), nullptr, [&] { warmed_at = health; });
        const std::vector<std::string> asked = server.requests();
        CHECK(health == 3 && chat == 2 && warmed_at == 3);
        CHECK(asked.size() == 5 && asked[0] == "GET /health" && asked[2] == "GET /health" && asked[3] == "POST /v1/chat/completions" && asked[4] == "POST /v1/chat/completions");
    }
    {
        // An older build without /health goes straight to the warm-up; a refused warm-up is an error, not a retry.
        std::atomic<int> chat{0};
        FakeHttp server([&](const std::string& method, const std::string&) -> std::pair<int, std::string> {
            if (method == "POST") { chat++; return {500, R"({"error": {"message": "failed to load"}})"}; }
            return {404, "{}"};
        });
        bool refused = false;
        try {
            wait_until_ready({server.url(), "m", ""}, std::chrono::steady_clock::now() + std::chrono::seconds(20), nullptr);
        } catch (const ModelUnavailable& error) {
            refused = std::string(error.what()).find("failed to load") != std::string::npos;
        }
        CHECK(refused && chat == 1);
    }
    {
        // Still loading at the deadline is an error; cancelling stops at once.
        FakeHttp server([](const std::string&, const std::string&) { return std::make_pair(503, std::string("{}")); });
        CHECK_THROWS(wait_until_ready({server.url(), "m", ""}, std::chrono::steady_clock::now() + std::chrono::milliseconds(700), nullptr));
        const CancelToken cancel = make_cancel();
        cancel->store(true);
        bool cancelled = false;
        try { wait_until_ready({server.url(), "m", ""}, std::chrono::steady_clock::now() + std::chrono::seconds(20), cancel); } catch (const Cancelled&) { cancelled = true; }
        CHECK(cancelled);
    }
    {
        // Chat and agent clients wait out a 503 "Loading model" instead of failing.
        std::atomic<int> chat{0};
        FakeHttp server([&](const std::string& method, const std::string&) -> std::pair<int, std::string> {
            if (method != "POST") return {404, "{}"};
            if (++chat < 3) return {503, R"({"error": {"message": "Loading model"}})"};
            return {200, "data: {\"choices\": [{\"delta\": {\"content\": \"Hello\"}}]}\n\ndata: [DONE]\n\n"};
        });
        OpenAIClient client({server.url(), "m", ""});
        const ModelReply reply = client.complete({ChatMessage{"user", "Hi", {}, ""}}, {}, nullptr, nullptr);
        CHECK(reply.text == "Hello" && chat == 3);
    }

    // The whole start, against a stand-in llama-server: stages tick only when they really pass.
    const fs::path fake = fake_llama_server(box.base);
    const fs::path file = box.base / "models" / "Coder-7B-Q4_K_M.gguf";
    GgufHeader().text("general.architecture", "qwen3moe").write(file, 4096);
    const LocalModel coder{"Coder-7B-Q4_K_M", file.string(), 4096, "Test"};
    if (program_output({"python3", "-c", "print(1)"}).empty()) {
        std::cerr << "  (python3 is missing: the stand-in server checks were skipped)\n";
    } else {
        std::vector<int> stages;
        setenv("MASON_FAKE_SERVER", "ok", 1);
        auto started = ModelServer::start(coder, fake.string(), 4096, true, nullptr, nullptr, [&](int stage) { stages.push_back(stage); });
        CHECK(started && started->running() && stages == std::vector<int>({0, 1, 2, 3}));
        started.reset();
        // The server stops on failure and the reason is the plain one.
        stages.clear();
        setenv("MASON_FAKE_SERVER", "arch", 1);
        std::string said;
        try {
            ModelServer::start(coder, fake.string(), 4096, true, nullptr, nullptr, [&](int stage) { stages.push_back(stage); });
        } catch (const RuntimeTooOld& error) {
            said = error.what() + std::string("|") + error.architecture;
        } catch (const std::exception& error) {
            said = error.what();
        }
        CHECK(said == "This llama.cpp can't run qwen9 models yet. Update llama.cpp and try again.|qwen9" && stages == std::vector<int>({0, 1}));
        setenv("MASON_FAKE_SERVER", "memory", 1);
        said.clear();
        try { ModelServer::start(coder, fake.string(), 4096, false, nullptr, nullptr); } catch (const std::exception& error) { said = error.what(); }
        CHECK(said == "Not enough GPU memory to load Coder-7B-Q4_K_M." || starts_with(said, "Not enough GPU memory: needs "));
        // A picture reader this llama.cpp doesn't know: the model runs without it, at once, and the next start doesn't try it.
        const fs::path reader = file.parent_path() / "mmproj-Coder-7B-F16.gguf";
        GgufHeader().text("general.architecture", "clip").write(reader, 64);
        setenv("MASON_FAKE_ARGS", (box.base / "args").c_str(), 1);
        for (int round = 0; round < 2; round++) {
            setenv("MASON_FAKE_SERVER", round == 0 ? "reader" : "ok", 1);
            const auto began = std::chrono::steady_clock::now();
            started = ModelServer::start(coder, fake.string(), 4096, true, nullptr, nullptr);
            CHECK(started && started->running() && started->reader_note == "Images are off: this llama.cpp can't read them for this model yet.");
            CHECK(std::chrono::steady_clock::now() - began < std::chrono::seconds(30) && read_file(box.base / "args").find("--mmproj") == std::string::npos);
            CHECK(llama::lacks(data_home(), fake.string()) == std::vector<std::string>{coder.path});
            started.reset();
        }
        // One that is damaged is left out too, but a newer llama.cpp is not the answer.
        fs::remove(data_home() / "runtime-check.json");
        setenv("MASON_FAKE_SERVER", "broken", 1);
        started = ModelServer::start(coder, fake.string(), 4096, true, nullptr, nullptr);
        CHECK(started && started->reader_note == "Images are off: the image reader beside this model didn't load." && llama::lacks(data_home(), fake.string()).empty());
        started.reset();
        setenv("MASON_FAKE_SERVER", "ok", 1);
        started = ModelServer::start(coder, fake.string(), 4096, true, nullptr, nullptr);
        CHECK(started && started->reader_note.empty() && read_file(box.base / "args").find("--mmproj") != std::string::npos);
        started.reset();
        unsetenv("MASON_FAKE_ARGS");
        // What an engine is too old for isn't promised, and "no images" from such a start is forgotten with that engine.
        DeclaredAbilities blind;
        blind.source = "llama.cpp", blind.vision = false, blind.tool_calls = true;
        abilities::remember(abilities::key_of_file(coder.path), blind, data_home());
        CHECK(abilities::known(coder, data_home()).reads_images());
        Preferences chosen = Preferences::load();
        const std::string own_before = chosen.runtime;
        chosen.runtime = fake.string();
        chosen.save();
        llama::save_lack(data_home(), llama::find(), coder.path);
        CHECK(!abilities::known(coder, data_home()).reads_images());
        fs::remove(data_home() / "runtime-check.json");
        fs::remove(data_home() / "model-declared.json");
        chosen.runtime = own_before;
        chosen.save();
        fs::remove(reader);
        CHECK(!reader_failed("ErrorOutOfDeviceMemory\nfailed to load multimodal model, 'x'") && !reader_failed("unknown model architecture: 'qwen9'"));
        CHECK(model_card::reader_notice("Images are off: x", "b13638", true).fix == model_card::Notice::Fix::UpdateEngine && model_card::reader_notice("Images are off: x", "", true).button.empty() && model_card::reader_notice("Images are off: x", "", false).fix == model_card::Notice::Fix::OpenReleases);
        // An engine that was asked and has no chip to use: a start on the processor, whatever was typed.
        setenv("MASON_FAKE_SERVER", "ok", 1);
        setenv("MASON_FAKE_DEVICES", "  (none)", 1);
        setenv("MASON_FAKE_ARGS", (box.base / "args").c_str(), 1);
        Preferences preferences = Preferences::load();
        const std::string runtime_before = preferences.runtime;
        preferences.runtime = fake.string();
        preferences.save();
        devices::forget(true);
        forget_memory_reading();
        CHECK(llama::find() == fake.string());
        started = ModelServer::start(coder, fake.string(), 4096, false, nullptr, nullptr, nullptr, CachePlan{"q8_0", -1});
        const std::string typed = read_file(box.base / "args");
        CHECK(started && started->cpu_only && started->devices.empty() && started->cache.kv == "f16" && started->cache.layers == -1);
        CHECK(typed.find("--device none") != std::string::npos && typed.find("-ngl 0") != std::string::npos && typed.find("q8_0") == std::string::npos);
        started.reset();
        // One that could not be asked is started as it was asked for.
        unsetenv("MASON_FAKE_DEVICES");
        devices::forget(true);
        forget_memory_reading();
        started = ModelServer::start(coder, fake.string(), 4096, false, nullptr, nullptr);
        CHECK(started && !started->cpu_only && read_file(box.base / "args").find("-ngl 999") != std::string::npos);
        started.reset();
        preferences.runtime = runtime_before;
        preferences.save();
        devices::forget(true);
        forget_memory_reading();
        unsetenv("MASON_FAKE_ARGS");
        unsetenv("MASON_FAKE_SERVER");
    }
    // A build whose libllama doesn't name the architecture is not even started.
    std::ofstream(fake.parent_path() / "libllama.so", std::ios::binary) << table;
    GgufHeader().text("general.architecture", "qwen4next").write(file, 4096);
    std::vector<int> gated;
    bool too_old = false;
    try {
        ModelServer::start(coder, fake.string(), 4096, true, nullptr, nullptr, [&](int stage) { gated.push_back(stage); });
    } catch (const RuntimeTooOld& error) {
        too_old = error.architecture == "qwen4next" && error.runtime == fake.string();
    }
    CHECK(too_old && gated == std::vector<int>({0}));
    unsetenv("MASON_DATA_HOME");
}

/// Paths small models use for the project, command output kept at both ends, and errors that say what to do next.
static void test_harness_fixes() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    const std::string root = workspace.root();
    // A3: "/", "/workspace", "./", the absolute root and paths under them are the project; nothing else absolute is.
    bool corrected = false;
    CHECK(workspace.relative_form("/", &corrected) == "." && corrected);
    CHECK(workspace.relative_form("/workspace", &corrected) == "." && corrected);
    CHECK(workspace.relative_form("/workspace/src/app.js", &corrected) == "src/app.js" && corrected);
    CHECK(workspace.relative_form("./", &corrected) == "." && corrected);
    CHECK(workspace.relative_form(root, &corrected) == "." && corrected);
    CHECK(workspace.relative_form(root + "/calc.py", &corrected) == "calc.py" && corrected);
    CHECK(workspace.relative_form("calc.py", &corrected) == "calc.py" && !corrected);
    CHECK(workspace.relative_form("/workspaces/x", &corrected) == "/workspaces/x" && !corrected);
    CHECK(workspace.read("/workspace/calc.py") == box.read("calc.py") && workspace.read(root + "/calc.py") == box.read("calc.py"));
    CHECK(workspace.files("/").paths == workspace.files(".").paths);
    CHECK_THROWS(workspace.read("/etc/passwd"));
    CHECK_THROWS(workspace.read(root + "/../outside.txt"));

    SessionStore store(box.home);
    const auto never = [](const ApprovalRequest&) { return false; };
    {
        // Corrected paths work and go on the ledger; they never count toward the two-path-errors stop.
        Session session = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "/workspace/calc.py"}}), call("list_files", {{"path", root}}), call("write_file", {{"path", root + "/notes/new.txt"}, {"content", "hello\n"}}),
                         call("read_file", {{"path", "/etc/hostname"}}), call("read_file", {{"path", "calc.py"}}), say("Done.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Look around.");
        CHECK(session.state == "Completed" && session.activities.size() == 5);
        CHECK(session.activities[0].state == "completed" && session.activities[0].subject == "calc.py" && session.activities[1].state == "completed" && session.activities[2].state == "completed");
        CHECK(box.read("notes/new.txt") == "hello\n");
        CHECK(session.activities[3].state == "failed");
        const auto paths = std::count_if(session.caught.begin(), session.caught.end(), [](const Caught& entry) { return entry.kind == "path"; });
        CHECK(paths == 4 && session.turns.back().caught.size() == session.caught.size());
        // The prompt names the workspace root as '.', not the absolute folder.
        CHECK(model.seen[0][0].content.find("Workspace root is '.'") != std::string::npos && model.seen[0][0].content.find(root) == std::string::npos);
    }

    // A4: the first and the last 32 KiB are kept, with the size left out between them.
    const CommandResult big = shell::run("seq 1 40000", workspace, false);
    CHECK(big.truncated && big.exit_code == 0 && big.output.size() < 70000);
    CHECK(starts_with(big.output, "1\n2\n3\n") && big.output.find("40000") != std::string::npos && big.output.find(" KiB omitted …]\n") != std::string::npos);
    shell::OutputKeeper keeper;
    const std::string head(shell::kOutputPart, 'h'), middle(10 * 1024, 'm'), tail(shell::kOutputPart, 't');
    keeper.add(head.data(), head.size());
    keeper.add(middle.data(), middle.size());
    keeper.add(tail.data(), tail.size());
    CHECK(keeper.clipped() && keeper.text() == head + "\n[… 10 KiB omitted …]\n" + tail);
    shell::OutputKeeper small;
    small.add("abc", 3);
    CHECK(!small.clipped() && small.text() == "abc");
    {
        // Clipped output is not a failure: the command's exit code decides.
        Session session = store.create(root, Permission::Auto);
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "seq 1 40000"}}), say("Counted.")};
        Agent agent(store, model, never, [](const AgentEvent&) {});
        agent.set_hooks_need_sandbox(false);
        if (shell::sandbox_available()) {
            agent.run(session, "Count.");
            CHECK(session.activities.size() == 1 && session.activities[0].state == "completed");
            CHECK(model.seen[1].back().content.find("40000") != std::string::npos && model.seen[1].back().content.find("characters left out of the middle") != std::string::npos);
        }
    }

    // A5: a snippet not found, found several times, or copied with read_file's line numbers each say what to do.
    box.write("twice.txt", "same\nsame\n");
    {
        Session session = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("edit_file", {{"path", "calc.py"}, {"old_text", "return a * b"}, {"new_text", "x"}}), call("edit_file", {{"path", "twice.txt"}, {"old_text", "same"}, {"new_text", "x"}}),
                         call("edit_file", {{"path", "calc.py"}, {"old_text", "1\tdef add(a, b):\n2\t    return a - b"}, {"new_text", "x"}}),
                         call("apply_edits", {{"path", "calc.py"}, {"edits", json::array({{{"old_text", "2:     return a - b"}, {"new_text", "x"}}})}}), say("I will read it again.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Fix calc.py.");
        CHECK(session.activities.size() == 4);
        CHECK(starts_with(session.activities[0].result, "old_text was not found in calc.py"));
        CHECK(starts_with(session.activities[1].result, "old_text matches 2 places in twice.txt"));
        CHECK(starts_with(session.activities[2].result, "old_text starts with line numbers from read_file; copy the text without them"));
        CHECK(session.activities[3].result.find("old_text starts with line numbers from read_file; copy the text without them") != std::string::npos);
        CHECK(std::count_if(session.caught.begin(), session.caught.end(), [](const Caught& entry) { return entry.kind == "stale_edit"; }) == 4);
    }
    {
        // A read that is clipped says where to go on with read_lines.
        std::string lines;
        for (int i = 1; i <= 4000; i++) lines += "line number " + std::to_string(i) + " with some padding text\n";
        box.write("long.txt", lines);
        Session session = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "long.txt"}}), say("Read.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Read long.txt.");
        const std::string shown = model.seen[1].back().content;
        static const std::regex next(R"(\[lines 1–\d+ of 4000\. Read more with read_file offset=(\d+)\.\])");
        std::smatch found;
        CHECK(std::regex_search(shown, found, next));
        if (!found.empty()) {
            const int start = std::stoi(found[1].str());
            CHECK(start > 1 && shown.find(std::to_string(start - 1) + "\tline number " + std::to_string(start - 1) + " ") != std::string::npos && shown.find("\n" + std::to_string(start) + "\t") == std::string::npos);
        }
        CHECK(shown.find("[File clipped.]") == std::string::npos);
    }
}

/// What models declare, Mason's record of runs, context suggestions and the "Mason caught" ledger.
static void test_model_abilities_and_records() {
    // B1: llama.cpp's /props and /v1/models, as two real models answer them.
    const json qwen_props = json::parse(R"({"default_generation_settings":{"n_ctx":32768},"modalities":{"vision":false,"audio":false},
        "chat_template_caps":{"supports_tool_calls":true,"supports_tools":true,"supports_parallel_tool_calls":true,"supports_system_role":true}})");
    const json qwen_models = json::parse(R"({"object":"list","data":[{"id":"qwen2.5-coder-7b-instruct-q4_k_m.gguf","object":"model","meta":{"vocab_type":2,"n_vocab":152064,"n_ctx_train":32768,"n_embd":3584,"n_params":7615616512,"size":4677120000}}]})");
    const DeclaredAbilities qwen = abilities::parse_llama(qwen_props, qwen_models);
    CHECK(qwen.vision == false && !qwen.reads_images() && qwen.tool_calls == true && qwen.context_train == 32768 && qwen.parameters == 7615616512LL && qwen.reasoning.empty());
    const std::vector<AbilityGroup> qwen_chips = abilities::chips(qwen);
    CHECK(qwen_chips.size() == 1 && qwen_chips[0].source == "Declared by the model file and llama.cpp");
    CHECK(qwen_chips[0].chips == (std::vector<std::string>{"Calls tools", "Up to 32K context", "7.6B parameters"}));
    const json inkling_props = json::parse(R"({"modalities":{"vision":true,"audio":false,"video":true},
        "chat_template_caps":{"supports_tool_calls":true,"reasoning_effort_levels":["none","minimal","low","medium","high","max"]}})");
    const json inkling_models = json::parse(R"({"data":[{"id":"inkling","meta":{"n_ctx_train":1048576,"n_params":27300000000}}]})");
    const DeclaredAbilities inkling = abilities::parse_llama(inkling_props, inkling_models);
    CHECK(inkling.vision == true && inkling.video == true && inkling.audio == false && inkling.reads_images() && inkling.context_train == 1048576);
    CHECK(inkling.reasoning == (std::vector<std::string>{"none", "minimal", "low", "medium", "high", "max"}));
    CHECK(abilities::chips(inkling)[0].chips == (std::vector<std::string>{"Reads images", "Reads video", "Calls tools", "Reasoning: minimal, low, medium, high, max", "Up to 1M context", "27.3B parameters"}));
    CHECK(abilities::context_words(262144) == "256K" && abilities::context_words(32768) == "32K" && abilities::context_words(1048576) == "1M" && abilities::parameter_words(27300000000LL) == "27.3B" && abilities::parameter_words(494000000) == "494M");
    // B1b: the chat template declares tool calls and reasoning before a start; levels come only from llama.cpp.
    CHECK(abilities::read_template("{% for m in messages %}{{ m.tool_calls | tojson }}{% endfor %}").tools && !abilities::read_template("{% if tools %}{% endif %}").reasoning);
    CHECK(abilities::read_template("{%- for call in message.tool_calls %}").tools && abilities::read_template("{{ '<think>' }}").reasoning);
    CHECK(abilities::read_template("{% if enable_thinking %}").reasoning && abilities::read_template("{{ reasoning_effort }}").reasoning);
    CHECK(!abilities::read_template("{{ bos_token }}{% for m in messages %}{{ m.content }}{% endfor %}").tools && !abilities::read_template("{{ toolsmith }}").tools);
    // The Hugging Face entry, before any download.
    const json entry = json::parse(R"({"id":"someone/Qwen3.5-27B-GGUF","pipeline_tag":"image-text-to-text","tags":["gguf","vision","license:apache-2.0","base_model:Qwen/Qwen3.5-27B"],
        "gguf":{"total":27320697856,"architecture":"qwen35","context_length":262144,"chat_template":"{%- if tools %}{{- m.tool_calls }}{%- endif %}{%- if enable_thinking %}<think>{%- endif %}","bos_token":"<|endoftext|>"}})");
    const DeclaredAbilities hub = abilities::parse_hub(entry);
    CHECK(hub.source == "hub" && hub.parameters == 27320697856LL && hub.context_train == 262144 && hub.architecture == "qwen35" && hub.tool_calls == true && hub.reasons && hub.vision == true);
    const std::vector<AbilityGroup> hub_chips = abilities::chips(hub);
    CHECK(hub_chips.size() == 2 && hub_chips[0].source == "Declared by its Hugging Face entry");
    CHECK(hub_chips[0].chips == (std::vector<std::string>{"Reads images", "Calls tools", "Reasoning", "Up to 256K context", "27.3B parameters"}));
    CHECK(hub_chips[1].chips == (std::vector<std::string>{"Card: Images and text, Vision"}));
    CHECK(abilities::parse_hub(json::parse(R"({"pipeline_tag":"any-to-any","tags":["audio"]})")).audio == true && !abilities::parse_hub(json::parse(R"({"pipeline_tag":"text-generation"})")).vision);
    CHECK(abilities::chip_lines(hub)[0] == "Declared by its Hugging Face entry: Reads images · Calls tools · Reasoning · Up to 256K context · 27.3B parameters");
    {
        // A GGUF header's own template, context and parameter count are shown before the model is started.
        Sandbox files;
        GgufHeader made;
        made.text("general.architecture", "llama").u32("llama.context_length", 131072);
        GgufHeader::put_text(made.body, "general.parameter_count");
        GgufHeader::put<uint32_t>(made.body, 10);
        GgufHeader::put<uint64_t>(made.body, 8030261248ULL);
        made.count++;
        made.text("tokenizer.chat_template", std::string(3000, ' ') + "{%- for call in message.tool_calls %}{{ call }}{%- endfor %}");
        const std::string header = made.header();
        const fs::path file = files.project / "Llama-3.1-8B-Q4_K_M.gguf";
        std::ofstream(file, std::ios::binary) << header;
        const DeclaredAbilities read = abilities::from_files(LocalModel{"Llama-3.1-8B-Q4_K_M", file.string(), 0, "test"}, files.home);
        CHECK(read.source == "file" && read.tool_calls == true && !read.reasons && read.context_train == 131072 && read.parameters == 8030261248LL);
        // Read once per path, size and time: a changed file is read again.
        CHECK(abilities::from_files(LocalModel{"Llama-3.1-8B-Q4_K_M", file.string(), 0, "test"}, files.home).parameters == 8030261248LL);
        {
            std::string changed = header;
            const std::string from = "llama.context_length";
            const size_t at = changed.find(from) + from.size() + 4;
            const uint32_t smaller = 65536;
            changed.replace(at, 4, reinterpret_cast<const char*>(&smaller), 4);
            std::ofstream(file, std::ios::binary) << changed << "x";
            CHECK(abilities::from_files(LocalModel{"Llama-3.1-8B-Q4_K_M", file.string(), 0, "test"}, files.home).context_train == 65536);
            std::ofstream(file, std::ios::binary) << header;
        }
        CHECK(abilities::chips(read)[0].source == "Declared by the model file" && abilities::chips(read)[0].chips == (std::vector<std::string>{"Calls tools", "Up to 128K context", "8B parameters"}));
    }
    // Nothing declared says so; other servers declare their own way.
    CHECK(abilities::chips(DeclaredAbilities{})[0].chips == (std::vector<std::string>{"Not declared"}));
    const DeclaredAbilities ollama = abilities::parse_ollama(json::parse(R"({"capabilities":["completion","tools","vision"],"model_info":{"general.architecture":"gemma3","general.parameter_count":4300000000,"gemma3.context_length":131072}})"));
    CHECK(ollama.source == "ollama" && ollama.vision == true && ollama.tool_calls == true && ollama.parameters == 4300000000LL && ollama.context_train == 131072 && ollama.architecture == "gemma3");
    const DeclaredAbilities studio = abilities::parse_lmstudio(json::parse(R"({"data":[{"id":"a","type":"llm"},{"id":"b","type":"vlm","capabilities":["tool_use"],"max_context_length":8192}]})"), "b");
    CHECK(studio.source == "lmstudio" && studio.vision == true && studio.tool_calls == true && studio.context_train == 8192);
    // The card's task and tags, without format, licence or region tags.
    CHECK(abilities::meaningful_tags("image-text-to-text", {"gguf", "ocr", "document", "license:apache-2.0", "en", "region:us", "base_model:x/y", "conversational", "imatrix"}) ==
          (std::vector<std::string>{"Images and text", "OCR", "documents"}));
    DeclaredAbilities card;
    card.pipeline_tag = "image-to-text";
    card.card_tags = {"ocr", "gguf"};
    CHECK(abilities::chips(card).back().chips == (std::vector<std::string>{"Card: Image to text, OCR"}) && abilities::chips(card).back().source == "Declared by its model card");
    CHECK(abilities::card_specialty(card) == "OCR");  // a tag naming the specialty says more than the broad task
    // The maker and the model family are not abilities; with nothing else left there is no Card chip.
    CHECK(abilities::meaningful_tags("", {"gemma", "google", "vision", "gemma3"}, 3, "google/gemma-3-4b-it-GGUF") == (std::vector<std::string>{"Vision"}));
    CHECK(abilities::meaningful_tags("", {"qwen", "qwen2"}, 3, "Qwen/Qwen2.5-Coder-7B-Instruct-GGUF").empty());
    CHECK(abilities::meaningful_tags("", {"ocr"}, 3, "someone/OCRia-1-GGUF") == (std::vector<std::string>{"OCR"}));
    DeclaredAbilities family;
    family.identity = "google/gemma-3-4b-it";
    family.card_tags = {"google", "gemma"};
    family.tool_calls = true;
    CHECK(abilities::chips(family).size() == 1 && abilities::chips(family)[0].chips == (std::vector<std::string>{"Calls tools"}));


    // B3: a run becomes a record; records merge and survive a second writer.
    Sandbox box;
    Session session;
    session.workspace = box.project.string();
    Turn earlier;
    earlier.first_activity = 0;
    session.turns.push_back(earlier);
    session.activities.push_back({"a0", "read_file", "x", "completed", ""});
    Turn turn;
    turn.first_activity = 1;
    turn.peak_prompt_tokens = 21400;
    turn.compactions = 1;
    turn.caught = {{"loop", "", now_iso(), ""}, {"loop", "", now_iso(), ""}, {"script_error", "", now_iso(), ""}};
    session.turns.push_back(turn);
    session.activities.push_back({"a1", "edit_file", "app.js", "completed", ""});
    session.activities.push_back({"a2", "apply_edits", "app.js", "failed", ""});
    session.activities.push_back({"a3", "run_shell", "npm test", "completed", ""});
    session.activities.push_back({"a4", "check_page", "index.html", "completed", ""});
    session.activities.push_back({"a5", "computer", "Paint\nClicked Save", "completed", ""});
    session.activities.push_back({"a6", "computer", "Paint\n✕ Paint is not allowed this session. Call request_app_access first.", "failed", ""});
    session.activities.push_back({"a7", "read_file", "x", "skipped", ""});
    session.ending = RunEnding{"done", 1};
    const ModelRecord delta = records::from_turn(session, 1, 32768, "Coder");
    CHECK(delta.coding.runs == 1 && delta.coding.completed == 1 && delta.tools.at("edit").ok == 1 && delta.tools.at("edit").failed == 1 && delta.tools.at("command").ok == 1 && delta.tools.at("page").ok == 1);
    CHECK(delta.tools.count("read") == 0 && delta.computer_use.steps == 2 && delta.computer_use.worked == 1 && delta.caught.at("loop") == 2 && delta.caught.at("script_error") == 1);
    CHECK(delta.contexts.at(32768).runs == 1 && delta.contexts.at(32768).peak_prompt_tokens == 21400 && delta.contexts.at(32768).ran_out_of_room == 0);
    records::record_run(box.home, "coder.gguf", "Coder", session, 32768);
    session.ending = RunEnding{"stopped", 0};
    session.turns.back().compactions = 4;  // more than three compactions: it ran out of room
    session.turns.back().peak_prompt_tokens = 30000;
    records::record_run(box.home, "coder.gguf", "Coder", session, 32768);
    records::record_start(box.home, "coder.gguf", "Coder", 65536, false, "out of memory", std::nullopt);
    records::record_start(box.home, "coder.gguf", "Coder", 32768, true, "", 18.0);
    const json file = json::parse(read_file(box.home / "model-records.json"));
    CHECK(file["version"] == 1 && file["models"].contains("coder.gguf"));
    const json& saved = file["models"]["coder.gguf"];
    CHECK(saved["jobs"]["coding"] == json({{"runs", 2}, {"completed", 1}, {"stopped", 1}, {"failed", 0}}));
    CHECK(saved["jobs"]["computerUse"] == json({{"steps", 4}, {"worked", 2}}) && saved["tools"]["edit"] == json({{"ok", 2}, {"failed", 2}}) && saved["caught"]["loop"] == 4);
    CHECK(saved["contexts"]["32768"]["runs"] == 2 && saved["contexts"]["32768"]["peakPromptTokens"] == 30000 && saved["contexts"]["32768"]["ranOutOfRoom"] == 1 && saved["contexts"]["32768"]["memoryGiB"] == 18.0);
    CHECK(saved["contexts"]["65536"]["startFailures"] == 1 && saved["contexts"]["65536"]["lastStartError"] == "out of memory" && saved["contexts"]["65536"]["memoryGiB"].is_null());
    // A record an older version saved, with its results of checks Mason no longer runs, still loads.
    const ModelRecord older = records::from_json(json::parse(R"({"name": "Old", "jobs": {"coding": {"runs": 5, "completed": 3, "needsVerification": 1, "stopped": 1, "failed": 0}, "visual": {"looks": 2, "yes": 2, "no": 0, "unsure": 0}, "computerUse": {"steps": 1, "worked": 1}}})"));
    CHECK(older.name == "Old" && older.coding.runs == 5 && older.coding.completed == 3 && older.coding.stopped == 1 && older.computer_use.steps == 1 && !records::to_json(older)["jobs"].contains("visual"));
    const std::optional<ModelRecord> coder = records::find("coder.gguf", box.home);
    CHECK(coder && records::from_json(records::to_json(*coder)).coding.runs == 2);
    ModelRecord merged = *coder;
    records::merge(merged, *coder);
    CHECK(merged.coding.runs == 4 && merged.contexts.at(32768).peak_prompt_tokens == 30000 && merged.caught.at("loop") == 8);
    // A write from elsewhere between two of ours is kept: each write reads the file again first.
    json other = file;
    other["models"]["other.gguf"] = records::to_json(ModelRecord{});
    write_file_atomic(box.home / "model-records.json", other.dump());
    records::update(box.home, "coder.gguf", [](ModelRecord& record) { record.coding.runs++; });
    CHECK(records::load(box.home).count("other.gguf") == 1 && records::find("coder.gguf", box.home)->coding.runs == 3);

    // B4 from the record.
    CHECK(records::track_heading(nullptr) == "No runs yet. This fills in as you use the model." && records::track_heading(&*coder) == "Track record here · from your last 2 runs");
    const std::vector<records::TrackRow> rows = records::track(*coder);
    CHECK(rows.size() == 5 && rows[0].label == "Edits applied" && rows[0].value == "2 of 4 edits" && rows[0].share && *rows[0].share == 0.5);
    CHECK(rows[2].label == "Page checks passed" && rows[2].value == "2 of 2 page checks" && rows[4].label == "Mason caught per run" && rows[4].value == "3 per run");
    ModelRecord fresh;
    fresh.coding.runs = 1;
    CHECK(records::track(fresh)[1].value == "none yet" && !records::track(fresh)[1].share);

    // B5: what is said beside a size. One that is not enough for coding says so, unless a run there went well.
    const int floor = sizes::coding_floor(), below = floor / 2;
    CHECK(records::context_note(below, nullptr) == "too small for the agent · memory measured when started");
    CHECK(records::context_note(floor, nullptr, "about 6.1–6.8 GiB estimated") == "about 6.1–6.8 GiB estimated");
    CHECK(records::context_note(32768, &*coder, "about 9 GiB estimated") == "worked in 1 run · peak 30K · ran out of room in 1 run · 18.0 GiB measured");
    CHECK(ends_with(records::context_note(65536, &*coder), "didn't start: out of memory"));
    ModelRecord small = *coder;
    small.contexts[below].runs = 1;
    CHECK(sizes::enough_for_coding(below, &small) && !sizes::enough_for_coding(below, &*coder) && sizes::enough_for_coding(floor, nullptr));
    CHECK(records::thousands(21400) == "21.4K");

    // The card saved with a download is read back before the model is ever started.
    HubRepository repository;
    repository.id = "someone/ocr-model-GGUF";
    repository.pipeline_tag = "image-to-text";
    repository.tags = {"gguf", "ocr", "documents"};
    abilities::save_download(box.home, box.project / "ocr-model-Q4_K_M.gguf", repository);
    const auto saved_card = abilities::card_of(box.project / "OCR-Model-Q4_K_M.gguf", box.home);
    CHECK(saved_card && saved_card->first == "image-to-text" && saved_card->second == (std::vector<std::string>{"gguf", "ocr", "documents"}));
    {
        // A model in the Hugging Face cache names its repository; its card is fetched once and kept.
        Sandbox cache;
        const fs::path folder = cache.project / "hub" / "models--someone--OCRia-1-GGUF" / "snapshots" / "abc";
        fs::create_directories(folder);
        std::ofstream(folder / "OCRia-1-Q4_K_M.gguf", std::ios::binary) << "not a real model";
        std::ofstream(folder / "Coder-Q4_K_M.gguf", std::ios::binary) << "not a real model";
        const LocalModel ocr{"OCRia-1-Q4_K_M", (folder / "OCRia-1-Q4_K_M.gguf").string(), 0, "Hugging Face cache"};
        CHECK(ocr.repository() == "someone/OCRia-1-GGUF");
        int asked = 0;
        const auto fetch = [&](const std::string& id) {
            asked++;
            CHECK(id == "someone/OCRia-1-GGUF");
            return json::parse(R"({"id":"someone/OCRia-1-GGUF","pipeline_tag":"image-to-text","tags":["gguf","ocr","documents","license:mit","region:us"]})");
        };
        abilities::fetch_cards({ocr}, cache.home, fetch);
        abilities::fetch_cards({ocr}, cache.home, fetch);
        CHECK(asked == 1);  // once, then from model-cards.json
        const DeclaredAbilities ocr_declared = abilities::from_files(ocr, cache.home);
        CHECK(abilities::chips(ocr_declared).back().chips == (std::vector<std::string>{"Card: Image to text, OCR, documents"}) && abilities::card_specialty(ocr_declared) == "OCR");
        CHECK(abilities::role_label(ocr, ocr_declared) == "OCR · reads images");
        // A repository that could not be read is remembered, and not asked again.
        int failed = 0;
        const LocalModel other{"x", (cache.project / "hub" / "models--a--b" / "x.gguf").string(), 0, "Hugging Face cache"};
        const auto refusing = [&](const std::string&) -> json { failed++; throw Error("offline"); };
        abilities::fetch_cards({other}, cache.home, refusing);
        abilities::fetch_cards({other}, cache.home, refusing);
        CHECK(failed == 1 && !abilities::cached_card("a/b", cache.home));
    }
}

/// Every ledger kind a scripted run can trigger is recorded on the session and the request, and on the record.
static void test_caught_ledger() {
    Sandbox box;
    SessionStore store(box.home);
    const auto never = [](const ApprovalRequest&) { return false; };
    box.write("index.html", "<!doctype html><h1>Hi</h1>");
    Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
    NamedModel model;
    model.called = "ledger-model";
    const std::string twice = "<!DOCTYPE html>\\n<html lang=\"en\">\\n<head>\\n    <style>\\n        body { margin: 0; }\\n    </style>\\n</head>\\n<body></body>\\n</html>";
    ModelReply recovered = say("```json\n{\"name\": \"read_file\", \"arguments\": {\"path\": \"calc.py\"}}\n```");
    ModelReply broken;
    broken.tool_calls.push_back({"call_broken", "read_file", "{\"path\": \"index.html\",}"});
    model.replies = {say(""),
                     recovered,
                     broken,
                     call("read_file", {{"path", "/workspace/index.html"}}),
                     call("write_file", {{"path", "page.html"}, {"content", twice}}),
                     call("edit_file", {{"path", "calc.py"}, {"old_text", "nothing like this"}, {"new_text", "x"}}),
                     call("list_files", {{"path", "."}}),
                     call("list_files", {{"path", "."}}),
                     call("list_files", {{"path", "."}}),
                     call("list_files", {{"path", "."}}),
                     call("list_files", {{"path", "."}})};
    std::vector<std::string> heard;
    std::vector<RunProgress> progress;
    Agent agent(store, model, never, [&](const AgentEvent& event) {
        if (event.kind == AgentEvent::Kind::Caught) heard.push_back(event.caught.kind);
        if (event.kind == AgentEvent::Kind::Progress) progress.push_back(event.progress);
    });
    agent.run(session, "Look at the page.");
    std::vector<std::string> kinds;
    for (const Caught& entry : session.caught) kinds.push_back(entry.kind);
    const auto has = [&](const std::string& kind) { return std::find(kinds.begin(), kinds.end(), kind) != kinds.end(); };
    CHECK(has("format") && has("recovered_call") && has("path") && has("escaped_write") && has("stale_edit") && has("loop"));
    CHECK(std::count(kinds.begin(), kinds.end(), "format") == 2);  // the empty reply and the repaired arguments
    CHECK(heard == kinds && session.turns.back().caught.size() == session.caught.size());
    CHECK(session.repeat_stop && session.turns.back().steps_saved == 0);  // no step limit, so no steps counted as saved
    CHECK(!progress.empty() && progress.back().caught == static_cast<int>(kinds.size()));
    CHECK(session.activities[1].state == "completed" && session.activities[1].subject == "index.html");  // the repaired call ran
    // Saved with the session, and in the outcome's words.
    const Session saved = SessionStore(box.home).sessions().front();
    CHECK(saved.caught.size() == session.caught.size() && saved.turns.back().caught.size() == session.caught.size() && saved.turns.back().steps_saved == session.turns.back().steps_saved);
    const std::string said = caught::outcome(session.caught);
    CHECK(starts_with(said, "Mason caught " + std::to_string(kinds.size()) + ": ") && said.find("1 loop stopped") != std::string::npos && said.find("loop warned") != std::string::npos && said.find("1 escaped write refused") != std::string::npos);
    // A warning reads as one, not as a stop (docs/design/harness-like-codex-claude.md §5).
    CHECK(caught::label("loop_warned") == "Warned about a loop" && caught::outcome({{"loop_warned", "", "", ""}}) == "Mason caught 1: 1 loop warned");
    CHECK(caught::label("script_error") == "Caught a JavaScript error" && caught::kinds().size() == 10 && std::count(caught::kinds().begin(), caught::kinds().end(), "compaction") == 0);
    CHECK(caught::outcome({{"loop", "", "", ""}, {"loop", "", "", ""}, {"script_error", "", "", ""}}) == "Mason caught 3: 2 loops stopped, 1 JavaScript error");
    // The run is on the model's record, with what was caught.
    const std::optional<ModelRecord> record = records::find("ledger-model", box.home);
    CHECK(record && record->coding.runs == 1 && record->coding.stopped == 1 && record->caught.at("loop") >= 1 && record->caught.at("escaped_write") == 1);
    // The live strip.
    RunProgress strip;
    strip.caught = 2;
    strip.tokens_per_second = 41.25;
    strip.prompt_tokens = 8100;
    strip.window = 32768;
    CHECK(strip.strip() == (std::vector<std::string>{"Mason caught 2", "41.2 tok/s", "8.1K / 32K"}));
    strip.caught = 0;
    CHECK(strip.strip().front() == "41.2 tok/s");  // no zero counters
}

/// The JSON report a delegate_task call handed back to the run, from the run's own messages.
static json helper_report(const Session& session) {
    for (const ChatMessage& message : session.messages) {
        if (message.role != "tool") continue;
        const json parsed = json::parse(message.content, nullptr, false);
        if (parsed.is_object() && parsed.contains("files_changed")) return parsed;
    }
    return json();
}

static void test_helpers() {
    // A helper edits only its files, cannot start another helper, and reports back as JSON; its steps go on the
    // model's record under the job "helper".
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        ModelReply repaired;
        repaired.tool_calls.push_back({"call_fix", "write_file", R"({"path": "calc.py", "content": "def add(a, b):\n    return a + b\n",})"});
        model.replies = {
            call("delegate_task", {{"task", "Make add return a + b.\nKeep the signature."}, {"files", {"./calc.py"}}}),
            call("delegate_task", {{"task", "Do it for me"}, {"files", {"calc.py"}}}),
            call("write_file", {{"path", "other.py"}, {"content", "print(1)\n"}}),
            repaired,
            say("Changed add to return a + b."),
            say("The helper fixed add."),
        };
        std::vector<std::string> cards;
        Agent agent(store, model, [](const ApprovalRequest&) { return false; }, [&](const AgentEvent& event) {
            if (event.kind == AgentEvent::Kind::Helper) cards.push_back(event.activity.helper);
        });
        agent.run(session, "Fix add with a helper.");
        CHECK(session.state == "Completed");
        CHECK(box.read("calc.py") == "def add(a, b):\n    return a + b\n" && !fs::exists(box.project / "other.py"));
        // The helper's own requests: a fresh context, without delegate_task, ask_user or suggest_note.
        CHECK(model.seen.size() == 6);
        if (model.seen.size() == 6) {
            const std::vector<ChatMessage>& fresh = model.seen[1];
            CHECK(fresh.size() == 2 && fresh[0].role == "system" && fresh[0].content.find("You are a helper of Mason Agent") != std::string::npos);
            CHECK(fresh[0].content.find("--- calc.py\ndef add(a, b):\n    return a - b\n") != std::string::npos);  // the listed file as it is now
            // No step limit unless the user set one, so no limits line (docs/design/harness-like-codex-claude.md §1).
            CHECK(fresh[1].content == "Make add return a + b.\nKeep the signature.");
            CHECK(fresh[1].content.find("Fix add with a helper.") == std::string::npos);  // nothing of the parent's conversation
            for (const std::string& name : model.seen_tools[1]) CHECK(name != "delegate_task" && name != "ask_user" && name != "suggest_note");
            CHECK(std::find(model.seen_tools[0].begin(), model.seen_tools[0].end(), "delegate_task") != model.seen_tools[0].end());  // the parent's first step offers it
            CHECK(model.seen[2].back().content == "Error: A helper cannot start another helper.");                         // depth 1
            CHECK(model.seen[3].back().content == "Error: Not written: this helper may only change calc.py.");             // the exact refusal
            CHECK(model.seen[5].back().role == "tool");  // the parent's next turn sees the report as a tool result
        }
        const json report = helper_report(session);
        CHECK(report.is_object() && report["done"] == true && report["summary"] == "Changed add to return a + b." && report["steps"] == 3 && report["caught"] == 1);
        CHECK(report["files_changed"] == json::array({{{"path", "calc.py"}, {"added", 1}, {"removed", 1}}}) && report["checks"].is_array() && !report.contains("stopped_because"));
        // The card: live while it ran, then the closing line.
        CHECK(!cards.empty());
        const auto last = cards.empty() ? std::nullopt : helpers::Card::from_text(cards.back());
        CHECK(last && !last->running && last->rows.size() == 3 && last->files == std::vector<std::string>{"calc.py"} && last->caught.size() == 1 && last->caught[0].kind == "format");
        if (last) {
            CHECK(helpers::title(*last) == "Helper · Make add return a + b.");
            CHECK(helpers::subtitle(*last) == "scripted · fresh context " + std::to_string(last->context_k) + "K · may edit calc.py · same access level as this run");
            CHECK(helpers::closing(*last) == "Report sent back to the main run: Changed add to return a + b.");
            CHECK(last->rows[1].state == "failed" && last->rows[2].added == 1 && last->rows[2].removed == 1);
        }
        const auto first = cards.empty() ? std::nullopt : helpers::Card::from_text(cards.front());
        CHECK(first && first->running && helpers::live_line(*first) == "↳ helper · Make add return a + b. · calc.py only · running step 1");
        // The helper's change is this request's too, so undo puts it back.
        CHECK(session.turns.back().changes.size() == 1 && session.turns.back().changes[0].path == "calc.py");
        CHECK(session.activities.size() == 1 && session.activities[0].tool == "delegate_task" && !session.activities[0].helper.empty());
        CHECK(scenes::kind_of("delegate_task") == scenes::Kind::Helper && scenes::kind_of("delegate_readonly") == scenes::Kind::Read);
        // The helper's own session is not in the session list.
        CHECK(SessionStore(box.home).sessions().size() == 1);
        // The record: one coding run (the parent), one helper task done, and the helper's tools and catch.
        const std::optional<ModelRecord> record = records::find("scripted", box.home);
        CHECK(record && record->coding.runs == 1 && record->helper.runs == 1 && record->helper.done == 1);
        CHECK(record && record->caught.count("format") && record->caught.at("format") == 1 && record->tools.count("edit") && record->tools.at("edit").ok == 1 && record->tools.at("edit").failed == 1);
        CHECK(record && records::to_json(*record)["jobs"]["helper"] == json({{"runs", 1}, {"done", 1}}));
    }
    // A helper never has more permission than its parent: in Review edits its write asks through the parent, and a
    // read-only run is not offered delegate_task at all.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::ReviewEdits);
        ScriptedModel model;
        model.replies = {
            call("delegate_task", {{"task", "Fix add"}, {"files", {"calc.py"}}}),
            call("write_file", {{"path", "calc.py"}, {"content", "def add(a, b):\n    return a + b\n"}}),
            say("The user declined the edit."),
            say("Not changed."),
        };
        std::vector<ApprovalRequest> asked;
        Agent agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request); return false; }, [](const AgentEvent&) {});
        agent.run(session, "Fix add.");
        CHECK(asked.size() == 1 && !asked.empty() && asked[0].tool == "write_file" && asked[0].subject == "calc.py");
        CHECK(box.read("calc.py") == "def add(a, b):\n    return a - b\n");
        const json report = helper_report(session);
        CHECK(report.is_object() && report["done"] == true && report["files_changed"].empty());
        Session reading = store.create(workspace.root(), Permission::ReadOnly);
        reading.ask_only = true;
        bool offered = false;
        for (const ToolSpec& tool : Agent::extra_tools(reading, workspace, false, box.home)) offered = offered || tool.name == "delegate_task";
        CHECK(!offered);
        Session building = store.create(workspace.root(), Permission::Auto);
        for (const ToolSpec& tool : Agent::extra_tools(building, workspace, false, box.home)) offered = offered || tool.name == "delegate_task";
        // Always sent when the run can edit, never behind enable_tools, so a model sees it without loading a group.
        CHECK(offered && tool_groups::group_of("delegate_task").empty());
        ScriptedModel refused;
        refused.replies = {call("delegate_task", {{"task", "Fix add"}, {"files", {"calc.py"}}}), say("Read only.")};
        Agent(store, refused, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(reading, "Fix add.");
        CHECK(box.read("calc.py") == "def add(a, b):\n    return a - b\n" && reading.activities.size() == 1 && reading.activities[0].state == "failed");
        // A helper that runs out of steps says why. It has the run's step limit (here 16), or none.
        Session limited = store.create(workspace.root(), Permission::WorkspaceEdits);
        ScriptedModel busy;
        busy.replies = {call("delegate_task", {{"task", "Read forever"}, {"files", {"calc.py"}}})};
        for (int i = 0; i < 16; i++) busy.replies.push_back(call("search_files", {{"query", "add" + std::to_string(i)}}));
        busy.replies.push_back(say("Gave up."));
        Agent parent(store, busy, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
        parent.action_limit = 16;
        parent.run(limited, "Read.");
        const json stopped = helper_report(limited);
        CHECK(stopped.is_object() && stopped["done"] == false && stopped["stopped_because"] == "step limit" && stopped["steps"] == 16);
        CHECK(records::find("scripted", box.home) && records::find("scripted", box.home)->helper.runs == 2 && records::find("scripted", box.home)->helper.done == 1);
    }
    // delegate_readonly: citations are checked against the files, and a request asks it at most 4 questions.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::ReviewEdits);
        ScriptedModel model;
        const std::string good = R"({"findings":[{"answer":"It subtracts b from a.","path":"calc.py","line":2,"quote":"return a - b"}]})";
        for (int i = 1; i <= 4; i++) {
            model.replies.push_back(call("delegate_readonly", {{"question", "What does add do? (" + std::to_string(i) + ")"}, {"paths", {"calc.py"}}}));
            model.replies.push_back(say(i == 2 ? R"({"findings":[{"answer":"It adds.","path":"calc.py","line":1,"quote":"return a + b"}]})" : i == 3 ? R"({"findings":[{"answer":"x","path":"other.py","line":1,"quote":"x"}]})" : good));
        }
        model.replies.push_back(call("delegate_readonly", {{"question", "One more?"}, {"paths", {"calc.py"}}}));
        model.replies.push_back(say("It subtracts."));
        Agent agent(store, model, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {});
        agent.run(session, "What does add do?");
        CHECK(session.activities.size() == 5);
        if (session.activities.size() == 5) {
            CHECK(session.activities[0].state == "completed" && session.activities[0].result == "calc.py:2  “return a - b”\n  It subtracts b from a.");
            CHECK(session.activities[1].state == "failed" && session.activities[1].result.find("citation calc.py:1 does not match the file") != std::string::npos);
            CHECK(session.activities[2].state == "failed" && session.activities[2].result.find("cited other.py, which it was not given") != std::string::npos);
            CHECK(session.activities[3].state == "completed");
            CHECK(session.activities[4].state == "failed" && session.activities[4].result.find("at most 4 questions per request") != std::string::npos);
        }
        // Its separate context holds only the question and the numbered file.
        CHECK(model.seen.size() >= 2 && model.seen[1].size() == 2 && model.seen[1][1].content.find("File calc.py:\n1\tdef add(a, b):\n2\t    return a - b") == 0);
    }
}

static void test_gpu_turns() {
    Sandbox box;
    // Two background runs with a slow model take turns: no two requests overlap.
    {
        std::mutex lock;
        std::vector<std::pair<std::chrono::steady_clock::time_point, std::chrono::steady_clock::time_point>> spans;
        struct Timed : ChatModel {
            std::mutex* lock;
            std::vector<std::pair<std::chrono::steady_clock::time_point, std::chrono::steady_clock::time_point>>* spans;
            std::string name() const override { return "timed"; }
            ModelReply complete(const std::vector<ChatMessage>&, const std::vector<ToolSpec>&, const std::function<void(const std::string&)>&, const CancelToken&) override {
                const auto began = std::chrono::steady_clock::now();
                std::this_thread::sleep_for(std::chrono::milliseconds(120));
                std::lock_guard<std::mutex> guard(*lock);
                spans->push_back({began, std::chrono::steady_clock::now()});
                return say("ok");
            }
        };
        auto run = [&] {
            Timed timed;
            timed.lock = &lock;
            timed.spans = &spans;
            gpu_lock::TakingTurns turns(timed, box.home, true);
            for (int i = 0; i < 3; i++) turns.complete({}, {}, nullptr, nullptr);
        };
        std::thread a(run), b(run);
        a.join();
        b.join();
        CHECK(spans.size() == 6);
        std::sort(spans.begin(), spans.end());
        bool overlapped = false;
        for (size_t i = 1; i < spans.size(); i++) overlapped = overlapped || spans[i].first < spans[i - 1].second;
        CHECK(!overlapped);
    }
    // A foreground request waiting goes before a background one, which says it is waiting for the GPU.
    {
        std::vector<std::string> order;
        std::mutex lock;
        std::atomic<bool> background_waited{false};
        std::optional<gpu_lock::Turn> held;
        held.emplace(box.home, true, nullptr);
        std::thread foreground([&] {
            const gpu_lock::Turn turn(box.home, false, nullptr);
            std::lock_guard<std::mutex> guard(lock);
            order.push_back("foreground");
        });
        for (int i = 0; i < 100 && !gpu_lock::foreground_waiting(box.home); i++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
        CHECK(gpu_lock::foreground_waiting(box.home));
        std::thread later([&] {
            const gpu_lock::Turn turn(box.home, true, nullptr, [&](bool waiting) { if (waiting) background_waited = true; });
            std::lock_guard<std::mutex> guard(lock);
            order.push_back("background");
        });
        std::this_thread::sleep_for(std::chrono::milliseconds(150));
        held.reset();
        foreground.join();
        later.join();
        CHECK(order == (std::vector<std::string>{"foreground", "background"}) && background_waited.load());
        CHECK(!gpu_lock::foreground_waiting(box.home));
        CHECK(std::string(gpu_lock::kWaiting) == "Waiting for the GPU");
    }
    // A turn on a thread that already holds one does not wait on itself.
    {
        const gpu_lock::Turn outer(box.home, false, nullptr);
        const gpu_lock::Turn inner(box.home, false, nullptr);
        CHECK(!inner.waited());
    }
}

static void test_background_runs() {
    // A run works in its own worktree, copied from the project as it stands; its states move Running → Needs your
    // OK → Running → Done; the watcher says so once each; /bg lists it, applies chosen files and discards it.
    Sandbox box;
    const Workspace workspace(box.project.string());
    const CommandResult made = shell::run("git init -q . && git add . && git -c user.name=t -c user.email=t@t.invalid commit -qm start", workspace, false);
    CHECK(made.exit_code == 0);
    if (made.exit_code != 0) return;
    box.write("calc.py", "def add(a, b):\n    return a - b\n\n\ndef twice(a):\n    return a * 2\n");
    box.write("notes.txt", "draft\n");
    const ModelEndpoint endpoint{"http://127.0.0.1:1", "m", ""};
    background::Watcher watcher;
    std::vector<std::pair<std::string, std::string>> told;
    auto notifier = [&](const std::string&, const std::string& title, const std::string& body) { told.push_back({title, body}); };
    watcher.poll(box.home, notifier);
    // The worker program here does nothing; the run's work is done by work() below, in this test.
    const std::string id = background::start("/bin/true", workspace, "Fix add so it adds.\nThen stop.", endpoint, Permission::ReviewEdits, box.home);
    const auto task = background::task(id, box.home);
    CHECK(task && task->isolated() && starts_with(task->branch, "mason/fix-add-so-it-adds-") && task->permission == Permission::ReviewEdits);
    if (!task || !task->isolated()) return;
    CHECK(task->title() == "Fix add so it adds." && fs::path(task->run_in).parent_path() == box.home / "worktrees");
    CHECK(read_file(fs::path(task->run_in) / "notes.txt") == "draft\n" && read_file(fs::path(task->run_in) / "calc.py").find("twice") != std::string::npos);
    CHECK(background::status(id, box.home).state == background::kRunning);

    ScriptedModel model;
    model.replies = {call("read_file", {{"path", "calc.py"}}), call("write_file", {{"path", "calc.py"}, {"content", "def add(a, b):\n    return a + b\n\n\ndef twice(a):\n    return a * 2\n"}}), say("Fixed add.")};
    model.on_request = [&](size_t number) { if (number == 2) std::this_thread::sleep_for(std::chrono::milliseconds(400)); };
    std::vector<std::string> states;
    auto seen = [&] {
        const std::string now = background::status(id, box.home).state;
        if (states.empty() || states.back() != now) states.push_back(now);
        return now;
    };
    int code = -1;
    std::optional<gpu_lock::Turn> foreground;
    foreground.emplace(box.home, false, nullptr);  // the user's own request holds the GPU when the run begins
    std::thread worker([&] { code = background::work(id, box.home, &model); });
    for (int i = 0; i < 200 && seen() != background::kWaitingGpu; i++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
    CHECK(states.back() == background::kWaitingGpu);
    foreground.reset();
    for (int i = 0; i < 300 && seen() != background::kNeedsOk; i++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
    CHECK(states.back() == background::kNeedsOk);
    watcher.poll(box.home, notifier);
    CHECK(told.size() == 1 && !told.empty() && told[0].first == "Fix add so it adds. needs your OK" && told[0].second == "Edit calc.py");
    watcher.poll(box.home, notifier);
    CHECK(told.size() == 1);  // once
    const std::string listed = background::bg_command("", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home);
    CHECK(listed == "1  Needs your OK · Edit calc.py  ·  Fix add so it adds.\n   /bg allow 1 or /bg deny 1");
    CHECK(background::bg_command("allow 1", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home) == "Allowed: Edit calc.py");
    for (int i = 0; i < 300 && seen() != background::kDone; i++) std::this_thread::sleep_for(std::chrono::milliseconds(5));
    worker.join();
    seen();
    CHECK(code == 0);
    CHECK(states.size() >= 5 && states.front() == background::kRunning && states.back() == background::kDone);
    const auto ok_at = std::find(states.begin(), states.end(), std::string(background::kNeedsOk));
    CHECK(ok_at != states.end() && ok_at + 1 != states.end() && *(ok_at + 1) == background::kRunning);  // Running again after the OK
    watcher.poll(box.home, notifier);
    CHECK(told.size() == 2 && told.size() == 2 && told[1].first == "Fix add so it adds. is done" && told[1].second == "In worktree " + task->branch + " · Mason caught 0");
    // The edit landed only in the worktree.
    CHECK(box.read("calc.py") == "def add(a, b):\n    return a - b\n\n\ndef twice(a):\n    return a * 2\n");
    CHECK(read_file(fs::path(task->run_in) / "calc.py").find("return a + b") != std::string::npos);
    const TaskStatus done = background::status(id, box.home);
    CHECK(done.files.size() == 1 && !done.files.empty() && done.files[0].path == "calc.py" && done.files[0].added == 1 && done.files[0].removed == 1 && done.files[0].hunks == 1);
    CHECK(!done.session.empty() && SessionStore(box.home).reload(done.session) && SessionStore(box.home).reload(done.session)->title == "Background: Fix add so it adds.");
    // Its session is listed under the project it was copied from, and /resume there finds it.
    {
        const std::string root = fs::weakly_canonical(box.project).string();
        const std::vector<Session> listed = SessionStore(box.home).sessions_in(root);
        const auto found = std::find_if(listed.begin(), listed.end(), [&](const Session& item) { return item.id == done.session; });
        CHECK(found != listed.end() && found->project == root && found->listed_under() == root && found->workspace == task->run_in);
    }
    // The list and the apply flow, as /bg says them.
    CHECK(background::bg_command("", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home) ==
          "1  Done · 1 file changed · Mason caught 0  ·  Fix add so it adds.\n   In worktree " + task->branch + " · Mason caught 0  ·  /bg apply 1");
    CHECK(background::bg_command("apply 1", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home) ==
          "Fix add so it adds. changed 1 file in worktree " + task->branch + ":\n  1  calc.py  +1 −1 · 1 hunk\n/bg apply 1 all copies every file into the project; /bg apply 1 1,3 copies the ones you choose.");
    CHECK_THROWS(background::bg_command("apply 1 2", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home));
    CHECK(background::bg_command("apply 1 1", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home) == "Applied 1 file to this project: calc.py.");
    CHECK(box.read("calc.py") == "def add(a, b):\n    return a + b\n\n\ndef twice(a):\n    return a * 2\n");
    CHECK(background::applied(id, box.home) == std::vector<std::string>{"calc.py"});
    // Discard asks first, then removes the worktree and its branch.
    const std::string asked = background::bg_command("discard 1", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home);
    CHECK(starts_with(asked, "Discard Fix add so it adds.? This removes its worktree ") && fs::exists(task->run_in));
    CHECK(background::bg_command("discard 1 confirm", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home) == "Discarded Fix add so it adds.: removed its worktree and the branch " + task->branch + ".");
    CHECK(!fs::exists(task->run_in) && trim(shell::run("git branch --list 'mason/*'", workspace, false).output).empty() && background::discarded(id, box.home));
    CHECK(background::bg_command("", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home).find("\n   discarded") != std::string::npos);
    CHECK_THROWS(background::bg_command("open 9", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home));
    CHECK(background::bg_command("open 1", workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home).find("write_file calc.py  →  completed") != std::string::npos);
    // /bg REQUEST starts a run in its own worktree.
    const std::string started = background::bg_command("Tidy the styles", workspace, endpoint, Permission::Auto, "/bin/true", box.home);
    CHECK(starts_with(started, "Started in the background: Tidy the styles. It works in its own copy of the project (worktree "));
    const auto newest = background::all(&workspace, box.home).at(0);
    CHECK(newest.first.prompt == "Tidy the styles" && newest.first.permission == Permission::Auto && newest.first.isolated());

    // A schedule that is due starts a background run with the schedule's permission.
    Schedule schedule;
    schedule.name = "nightly";
    schedule.workspace = workspace.root();
    schedule.prompt = "Run the tests";
    schedule.endpoint = endpoint;
    schedule.automatic = false;
    schedules::save({schedule}, box.home);
    const std::string outcome = schedules::start(schedule, box.home, "/bin/true");
    CHECK(outcome == "Started in the background. /bg lists it.");
    bool scheduled = false;
    for (const auto& [run, state] : background::all(&workspace, box.home)) {
        if (run.schedule == schedule.id) scheduled = run.permission == Permission::ReadOnly && run.prompt == "Run the tests" && run.isolated();
    }
    CHECK(scheduled);
    CHECK(schedules::load(box.home)[0].last_outcome == outcome && schedules::load(box.home)[0].last_run > 0);
}

static void test_background_without_git() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    const ModelEndpoint endpoint{"http://127.0.0.1:1", "m", ""};
    bool asked = false;
    try {
        background::bg_command("Fix add", workspace, endpoint, Permission::Auto, "/bin/true", box.home);
    } catch (const background::NotARepository&) {
        asked = true;
    }
    CHECK(asked);
    const std::string here = background::bg_command("--here Fix add", workspace, endpoint, Permission::Auto, "/bin/true", box.home);
    CHECK(here == "Started in the background: Fix add. No git repository: this run edits your project folder directly. /bg lists it.");
    const auto run = background::all(&workspace, box.home).at(0);
    CHECK(!run.first.isolated() && run.first.run_in == fs::weakly_canonical(box.project).string());
    // Choosing the folder once is remembered for the project.
    background::remember_here(workspace, box.home);
    CHECK(background::runs_here(workspace, box.home));
    CHECK(starts_with(background::bg_command("Fix it again", workspace, endpoint, Permission::Auto, "/bin/true", box.home), "Started in the background: Fix it again. No git repository"));
    // Or Git is initialised, with an empty first commit, and the run gets its own copy.
    Sandbox other;
    const Workspace fresh(other.project.string());
    const std::string made = background::bg_command("--init Fix add", fresh, endpoint, Permission::Auto, "/bin/true", other.home);
    CHECK(starts_with(made, "Started in the background: Fix add. It works in its own copy of the project (worktree "));
    const auto copied = background::all(&fresh, other.home).at(0);
    CHECK(copied.first.isolated() && read_file(fs::path(copied.first.run_in) / "calc.py") == "def add(a, b):\n    return a - b\n");
    CHECK(shell::run("git status --porcelain", fresh, false).output.find("?? calc.py") != std::string::npos);  // the user's files are left as they were
}

// ---- the Models page (docs/design/models-page.md) ------------------------------------------------------------------

static models_view::Machine card_machine(double gib) {
    models_view::Machine machine;
    machine.gpu = "Test GPU";
    machine.gpu_total = gib * kGiB;
    machine.ram_total = 64 * kGiB;
    return machine;
}

static void test_models_page_picks() {
    using namespace models_view;
    const Machine machine = card_machine(24);  // about 22.6 GB models can use
    Machine busy = machine;
    busy.gpu_used = 23 * kGiB;
    CHECK(usable_bytes(busy) == 0);
    CHECK(gb_text(usable_bytes(machine)) == "22.6 GB" && gb_text(0.5 * kGiB) == "512 MB" && k_text(65536) == "64k" && tokens_text(16384) == "16,384 tokens");
    // Sizing: the largest build that fits all on the card with room for coding; picture readers are never picked.
    HubRepository mid{"Qwen/Mid-GGUF", "main", "apache-2.0", false, {{"Mid-Q4_K_M.gguf", static_cast<int64_t>(9 * kGiB), ""}, {"Mid-Q8_0.gguf", static_cast<int64_t>(16 * kGiB), ""}, {"mmproj-Mid-F16.gguf", static_cast<int64_t>(2 * kGiB), ""}}};
    HubRepository big{"bartowski/Big-GGUF", "main", "", false, {{"Big-Q4_K_M.gguf", static_cast<int64_t>(19 * kGiB), ""}, {"Big-Q8_0.gguf", static_cast<int64_t>(30 * kGiB), ""}}};
    HubRepository small{"unsloth/Small-GGUF", "main", "", false, {{"Small-Q4_K_M.gguf", static_cast<int64_t>(4 * kGiB), ""}}};
    CHECK(sized_build(mid, usable_bytes(machine))->file == "Mid-Q8_0.gguf" && sized_build(big, usable_bytes(machine))->file == "Big-Q4_K_M.gguf");
    CHECK(!sized_build(big, usable_bytes(card_machine(12))));
    // A part of a split model is never picked by its size; quantisations outside the short list still get a name.
    HubRepository split{"unsloth/Huge-GGUF", "main", "", false, {{"Q8_0/Huge-Q8_0-00001-of-00004.gguf", static_cast<int64_t>(2 * kGiB), ""}, {"Huge-UD-Q3_K_XL.gguf", static_cast<int64_t>(12 * kGiB), ""}}};
    CHECK(too_coarse({"Big-UD-IQ1_M.gguf", 1, ""}) && too_coarse({"Big-IQ2_XXS.gguf", 1, ""}) && too_coarse({"Big-Q2_K.gguf", 1, ""}) && too_coarse({"Big-IQ3_XS.gguf", 1, ""}) && too_coarse({"Big-Q3_K_S.gguf", 1, ""}));
    CHECK(!too_coarse({"Big-Q3_K_M.gguf", 1, ""}) && !too_coarse({"Big-IQ3_M.gguf", 1, ""}) && !too_coarse({"Big-UD-Q3_K_XL.gguf", 1, ""}) && !too_coarse({"Big-Q4_K_M.gguf", 1, ""}));
    CHECK(!sized_build(HubRepository{"unsloth/Tiny-GGUF", "main", "", false, {{"Tiny-UD-IQ1_M.gguf", static_cast<int64_t>(4 * kGiB), ""}}}, usable_bytes(machine)));
    CHECK(draft_head({"MTP/mtp-Big-Q8_0.gguf", 1, ""}) && draft_head({"eagle3-big-BF16.gguf", 1, ""}) && !draft_head({"Big-Q8_0.gguf", 1, ""}));
    CHECK(split_part(split.builds[0]) && !split_part(split.builds[1]) && sized_build(split, usable_bytes(machine))->file == "Huge-UD-Q3_K_XL.gguf");
    CHECK(quant_of(split.builds[1]) == "UD-Q3_K_XL" && quant_of({"Model-MXFP4_MOE.gguf", 1, ""}) == "MXFP4_MOE" && quant_of({"Model-Q4_K_M.gguf", 1, ""}) == "Q4_K_M" && quant_of({"model.gguf", 1, ""}).empty());
    CHECK(best_fit(mid, machine) == std::optional<std::string>("Mid-Q8_0.gguf") && !best_fit(big, card_machine(12)));
    // The variants of a repository shaped like unsloth/Qwen3.8-27B-GGUF: every quantisation at the top level, BF16 split
    // in a folder of its own (one variant), a prediction head in MTP/, two projectors and an importance matrix.
    {
        const auto sibling = [](const std::string& name, int64_t bytes, char fill) { return json{{"rfilename", name}, {"lfs", {{"size", bytes}, {"sha256", std::string(64, fill)}}}}; };
        json siblings = json::array({json{{"rfilename", ".gitattributes"}}, sibling("BF16/Qwen3.8-27B-BF16-00002-of-00002.gguf", 4671576000, 'b'),
                                     sibling("BF16/Qwen3.8-27B-BF16-00001-of-00002.gguf", 49986159616, 'a'), sibling("MTP/mtp-Qwen3.8-27B-Q4_0.gguf", 1369590656, 'c'),
                                     sibling("Qwen3.8-27B-Q4_0.gguf", 16056478688, 'd'), sibling("Qwen3.8-27B-Q8_0.gguf", 29047086048, 'e'),
                                     sibling("Qwen3.8-27B-UD-IQ1_M.gguf", 6729166848, 'f'), sibling("Qwen3.8-27B-UD-Q4_K_XL.gguf", 17659407264, '0'),
                                     sibling("Qwen3.8-27B-UD-Q8_K_XL.gguf", 31457991680, '1'), sibling("imatrix_unsloth.gguf", 13642656, '2'),
                                     sibling("mmproj-BF16.gguf", 931146432, '3'), sibling("mmproj-F16.gguf", 927607488, '4'), json{{"rfilename", "README.md"}}});
        const std::vector<HubBuild> builds = hub_builds(siblings);
        std::vector<std::string> rows;
        for (const HubBuild& build : builds) {
            if (!build.is_projector() && !draft_head(build)) rows.push_back(quant_of(build));
        }
        CHECK((rows == std::vector<std::string>{"UD-IQ1_M", "Q4_0", "UD-Q4_K_XL", "Q8_0", "UD-Q8_K_XL", "BF16"}));
        const auto bf16 = std::find_if(builds.begin(), builds.end(), [](const HubBuild& build) { return quant_of(build) == "BF16" && !build.is_projector(); });
        CHECK(bf16 != builds.end() && bf16->file == "BF16/Qwen3.8-27B-BF16-00001-of-00002.gguf" && bf16->bytes == 49986159616 + 4671576000 && bf16->parts.size() == 2 &&
              bf16->parts[1].file == "BF16/Qwen3.8-27B-BF16-00002-of-00002.gguf" && bf16->files().size() == 2);
        // The head and the projectors are still listed (the picture-reader checkbox uses a projector); the matrix is not.
        CHECK(std::count_if(builds.begin(), builds.end(), [](const HubBuild& build) { return build.is_projector(); }) == 2);
        CHECK(std::count_if(builds.begin(), builds.end(), [](const HubBuild& build) { return draft_head(build); }) == 1);
        CHECK(std::none_of(builds.begin(), builds.end(), [](const HubBuild& build) { return build.file.find("imatrix") != std::string::npos; }));
        // A split model with a part missing is not offered; a download of a split model fetches every part.
        json missing = json::array({sibling("Q8_0/Huge-Q8_0-00001-of-00003.gguf", 10, 'a'), sibling("Q8_0/Huge-Q8_0-00003-of-00003.gguf", 10, 'b')});
        CHECK(hub_builds(missing).empty());
        const HubRepository repository{"unsloth/Qwen3.8-27B-GGUF", std::string(40, 'a'), "", false, builds};
        const UnfinishedDownload job = downloads::prepare(repository, *bf16);
        CHECK(job.files.size() == 2 && job.total() == bf16->bytes && job.key() == "unsloth/Qwen3.8-27B-GGUF/BF16/Qwen3.8-27B-BF16-00001-of-00002.gguf" && job.name == "Qwen3.8-27B BF16");
    }
    // What a file would fit before it is downloaded: its sizes are the model's own, with no upper limit.
    const bool roomy = sizes::coding_floor() < 32768;
    const std::string all32 = roomy ? "● All on graphics card · 32k context" : "◐ Just fits · keep context near 32k";
    CHECK(file_fit(mid.builds[1], machine).text == all32);
    CHECK(file_fit(small.builds[0], machine, 1048576).text == "● All on graphics card · 256k context");
    CHECK(file_fit(big.builds[1], machine).text == "◐ Graphics + memory" && file_fit(big.builds[1], machine).tone == Tone::Tight);
    CHECK(picks_note().find("room for " + k_text(sizes::coding_floor()) + " context") != std::string::npos && k_text(1048576) == "1M" && k_text(131072) == "128k");
    // One ranked list with a single top pick.
    Candidate a{small, false, "", 10, true}, b{mid, true, "qwen3", 5, true}, c{big, false, "", 1, true};
    Sandbox box;
    const std::string here = (box.base / "Small-Q4_K_M.gguf").string();
    const std::vector<LocalModel> local = {{"Small-Q4_K_M", here, static_cast<int64_t>(4 * kGiB), "test"}, {"Older-Q4_K_M", (box.base / "older.gguf").string(), static_cast<int64_t>(8 * kGiB), "test"}};
    std::map<std::string, ModelRecord> records;
    records[abilities::key_of_file(local[1].path)].coding.runs = 4;
    records[abilities::key_of_file(local[1].path)].coding.completed = 3;
    const std::vector<Pick> picks = choose_picks({c, a, b}, machine, local, {{local[1].path, "qwen3"}}, records, "qwen3");
    CHECK(picks.size() == 3);
    if (picks.size() == 3) {
        CHECK(picks[1].name == "Small" && picks[1].local_path == here);
        CHECK(picks[0].recommended && picks[0].name == "Mid" && picks[0].publisher == "Qwen" && picks[0].quant == "Q8_0");
        CHECK(!picks[0].tight && picks[0].checklist.front().second == "Declares tool calls · thinking");
        CHECK(picks[0].checklist.back().second == "Same family you use now: 3 of 4 runs finished");
        // Its bar is amber when the room it has is no more than the coding floor.
        CHECK(picks[2].name == "Big" && picks[2].tight == (16384 <= sizes::coding_floor()) && picks[2].fit.find("16k context") != std::string::npos);
        CHECK(picks[2].checklist[1] == (std::pair<bool, std::string>{false, "No picture reader"}));
    }
    CHECK(choose_picks({c}, card_machine(12), {}, {}, {}, "").empty());
    {
        // A family the user's runs finished with moves up.
        auto sized = [](const std::string& id, double gib) { return HubRepository{id, "main", "", false, {{"M-Q4_K_M.gguf", static_cast<int64_t>(gib * kGiB), ""}}}; };
        Candidate d{sized("unsloth/D-GGUF", 4), false, "", 10}, e{sized("unsloth/E-GGUF", 9), false, "llama", 100}, f{sized("unsloth/F-GGUF", 12), false, "gemma", 300}, g{sized("unsloth/G-GGUF", 19), false, "", 5};
        std::vector<Pick> chosen = choose_picks({g, f, e, d}, machine, {}, {}, {}, "");
        CHECK(chosen.size() == 4 && chosen[0].name == "F" && chosen[3].name == "G");
        const std::vector<LocalModel> mine = {{"Mine", "/m/mine.gguf", 1, "test"}};
        std::map<std::string, ModelRecord> mine_records;
        mine_records["mine.gguf"].coding.runs = 4;
        mine_records["mine.gguf"].coding.completed = 3;
        chosen = choose_picks({g, f, e, d}, machine, mine, {{"/m/mine.gguf", "llama"}}, mine_records, "");
        CHECK(chosen.size() == 4 && chosen[0].name == "E" && chosen[0].checklist.back() == (std::pair<bool, std::string>{true, "Same family as your llama models: 3 of 4 runs finished"}));
        chosen = choose_picks({f, d}, machine, {}, {}, {}, "");
        CHECK(chosen.size() == 2 && chosen[0].recommended && chosen[0].name == "F" && chosen[1].name == "D");
        Machine low;
        low.ram_total = 8 * kGiB;
        low.ram_used = 4.7 * kGiB;
        Candidate tiny{sized("a/Tiny-GGUF", .135), false, "", 100};
        tiny.repository.entry = json::parse(R"({"gguf":{"context_length":8192,"chat_template":"{{message}}"}})");
        Candidate short_model{sized("a/Short-GGUF", 1.9), false, "", 5, true};
        chosen = choose_picks({tiny, short_model}, low, {}, {}, {}, "");
        CHECK(chosen.size() == 2 && chosen[0].fit.find("4k context") != std::string::npos && chosen[1].fit.find("8k context") != std::string::npos);
        CHECK(chosen.back().checklist[0].second == "Tool calls not declared");
        // Cached for 24 hours.
        cache_candidates({e, f}, box.home, 1765022400);
        const auto cached = cached_candidates(box.home, 1765022400 + 3600);
        CHECK(cached && cached->size() == 2 && (*cached)[1].repository.id == "unsloth/F-GGUF" && (*cached)[1].downloads == 300 && (*cached)[1].repository.builds.size() == 1 && (*cached)[0].architecture == "llama");
        CHECK(!cached_candidates(box.home, 1765022400 + 25 * 3600));
    }
    // Small, stable chat models remain eligible even in crowded listings.
    const json tools_entry = json::parse(R"({"gguf":{"chat_template":"{{ messages[0].tool_calls }}"}})");
    const json plain_entry = json::parse(R"({"gguf":{"total":135000000,"chat_template":"{{ bos_token }}"}})");
    for (const bool crowded : {false, true}) {
        std::vector<std::string> asked, inspected;
        const std::vector<Candidate> found = find_candidates(nullptr, make_cancel(), [&](const std::string& query) {
            asked.push_back(query);
            std::vector<HubModel> list;
            if (query == "author:unsloth") {
                list.push_back({"unsloth/Coder-GGUF", 500, 0, {"gguf"}, "text-generation", false, tools_entry, "2025-11-01T00:00:00.000Z"});
                list.push_back({"unsloth/Old-GGUF", 900, 0, {"gguf"}, "text-generation", false, tools_entry, "2024-06-01T00:00:00.000Z"});
                list.push_back({"unsloth/Plain-GGUF", 800, 0, {"gguf"}, "text-generation", false, plain_entry, "2025-10-01T00:00:00.000Z"});
            }
            if (query == "author:Qwen") list.push_back({"Qwen/Gated-GGUF", 700, 0, {"gguf"}, "text-generation", true, tools_entry, "2025-10-01T00:00:00.000Z"});
            if (query == "author:bartowski") throw Error("Hugging Face did not answer.");
            if (crowded && query == "author:lmstudio-community") {
                for (int i = 0; i < 35; i++) list.push_back({"lmstudio-community/M" + std::to_string(i) + "-GGUF", 1000 + i, 0, {"gguf"}, "text-generation", false, tools_entry, "2025-12-01"});
            }
            return list;
        }, [&](const std::string& id) {
            inspected.push_back(id);
            HubRepository repository{id, "main", "", false, {{"Coder-Q4_K_M.gguf", static_cast<int64_t>(5 * kGiB), ""}}};
            repository.entry = id == "unsloth/Plain-GGUF" ? plain_entry : tools_entry;
            return repository;
        });
        CHECK(asked == (std::vector<std::string>{"author:ggml-org", "author:unsloth", "author:bartowski", "author:Qwen", "author:lmstudio-community"}));
        if (!crowded) {
            CHECK(found.size() == 3 && found[0].repository.id == "unsloth/Plain-GGUF" && !found[0].tools && found[1].repository.id == "unsloth/Old-GGUF");
        } else {
            CHECK(found.size() == 30 && found[0].repository.id == "unsloth/Plain-GGUF" && inspected.size() == 30);
            CHECK(std::none_of(found.begin(), found.end(), [](const Candidate& item) { return item.repository.id == "unsloth/Coder-GGUF"; }));
        }
    }
    // Discover's facts, counts and dates.
    CHECK(downloads_text(11200000) == "11.2M" && downloads_text(908000) == "908k" && downloads_text(4120) == "4,120");
    const std::time_t now = 1765022400;  // 2025-12-06 12:00 UTC
    CHECK(date_text("2025-12-03T08:00:00.000Z", now) == "3 days ago" && date_text("2025-08-26", now) == "26 Aug" && date_text("2024-12-02", now) == "2 Dec 2024" && date_text("", now).empty());
    const std::vector<Fact> facts = result_facts({"unsloth/Coder-GGUF", 10, 0, {"gguf"}, "text-generation", false, tools_entry}, 2);
    CHECK(facts.size() == 2 && facts[0].text == "tool calls" && facts[0].tone == Tone::Good && facts[1].text == "2 on this PC");
    CHECK(result_facts({"x/y", 1, 0, {}, "text-generation", false, nullptr}, 0)[0].text == "tool calls not declared");
}

static void test_models_page_library() {
    using namespace models_view;
    DeclaredAbilities tools;
    tools.tool_calls = true;
    // What a model declares beside what it did here.
    ModelRecord record;
    const std::vector<AbilityRow> rows = ability_rows(tools, nullptr, 32768);
    CHECK(rows.size() == 5 && rows[0].ability == "Calls tools" && rows[0].declared == "declared" && rows[0].proven == "not yet used");
    CHECK(rows[2].declared == "32k declared" && rows[4].ability == "Reads images" && rows[4].declared == "not declared");
    record.coding.runs = 14;
    record.coding.completed = 6;
    CHECK(ability_rows(tools, &record, 32768)[1].proven == "6 of 14" && !ability_rows(tools, &record, 32768)[1].proven_good);
    // Context sizes count thousands of 1024 tokens, the way models declare them.
    record.contexts[32768].peak_prompt_tokens = 20480;
    CHECK(ability_rows(tools, &record, 32768)[2].proven == "proven to 20k");
}

// The speed measured here (docs/design/models-page.md): kept with the model's record, the same shape on every platform.
static void test_models_page_speed() {
    Sandbox box;
    CHECK(!records::find("qwen4.gguf", box.home));
    // A measured speed is kept to one decimal, and a reply that didn't say how fast keeps the last one.
    records::record_speed(box.home, "qwen4.gguf", "Qwen4", 131.26);
    records::record_speed(box.home, "qwen4.gguf", "Qwen4", 0);
    records::record_speed(box.home, "qwen4.gguf", "Qwen4", -3);
    records::record_speed(box.home, "qwen4.gguf", "Qwen4", std::nan(""));
    records::record_speed(box.home, "", "Nobody", 50);
    std::optional<ModelRecord> kept = records::find("qwen4.gguf", box.home);
    CHECK(kept && kept->name == "Qwen4" && kept->speed && kept->speed->tokens_per_second == 131.3 && !kept->speed->at.empty());
    CHECK(records::measured(131.26) && records::measured(131.26)->tokens_per_second == 131.3 && !records::measured(0) && !records::measured(0.04) && !records::measured(100000));
    // model-records.json keeps it at models[key].speed with the shared keys.
    json stored = json::parse(read_file(box.home / "model-records.json"));
    const json shape = stored["models"]["qwen4.gguf"]["speed"];
    CHECK(shape.is_object() && shape.size() == 2 && shape["tokensPerSecond"] == 131.3 && shape["at"].is_string() && shape["at"].get<std::string>().find('T') != std::string::npos);
    CHECK(stored["models"].size() == 1);
    // A model that was never measured has no speed entry, and later record writes keep the speed.
    records::update(box.home, "other.gguf", [](ModelRecord& record) { record.coding.runs = 1; });
    records::update(box.home, "qwen4.gguf", [](ModelRecord& record) { record.coding.runs++; });
    stored = json::parse(read_file(box.home / "model-records.json"));
    CHECK(!stored["models"]["other.gguf"].contains("speed") && stored["models"]["qwen4.gguf"]["speed"]["tokensPerSecond"] == 131.3 && stored["models"]["qwen4.gguf"]["jobs"]["coding"]["runs"] == 1);
    // A record written while Mason still had its coding test, or by another platform, still reads. The old entry is
    // left out of what is read and of what is written back.
    write_file_atomic(box.home / "model-records.json",
                      R"({"version":1,"models":{"mac.gguf":{"name":"From macOS","jobs":{"coding":{"runs":3,"completed":2},"test":{"runs":3,"finished":true,"passing":4,"of":4,"tokensPerSecond":88}},"speed":{"tokensPerSecond":8.44,"at":"2026-12-06T09:00:00Z"}},"old.gguf":{"name":"Old","jobs":{"test":{"runs":1,"tokensPerSecond":88}}}}})");
    const std::optional<ModelRecord> read = records::find("mac.gguf", box.home);
    CHECK(read && read->name == "From macOS" && read->coding.runs == 3 && read->coding.completed == 2 && read->speed && read->speed->tokens_per_second == 8.44 && read->speed->at == "2026-12-06T09:00:00Z");
    CHECK(records::find("old.gguf", box.home) && !records::find("old.gguf", box.home)->speed);
    records::update(box.home, "mac.gguf", [](ModelRecord&) {});
    stored = json::parse(read_file(box.home / "model-records.json"));
    CHECK(!stored["models"]["mac.gguf"]["jobs"].contains("test") && !stored["models"]["old.gguf"]["jobs"].contains("test") && !stored["models"]["old.gguf"].contains("speed"));
    CHECK(stored["models"]["mac.gguf"]["speed"] == json({{"tokensPerSecond", 8.44}, {"at", "2026-12-06T09:00:00Z"}}));

    // The words: a whole number from 9.95 up, one decimal below, and the cell of a model never measured.
    const ModelRecord empty;
    CHECK(records::speed_text(131.26) == "131 tok/s" && records::speed_text(8.44) == "8.4 tok/s" && records::speed_text(9.96) == "10 tok/s" && records::speed_text(9.95) == "10 tok/s" && records::speed_text(9.94) == "9.9 tok/s" &&
          records::speed_text(8) == "8.0 tok/s");
    CHECK(read && records::speed_cell(&*read) == "8.4 tok/s" && records::speed_cell(nullptr) == "Not measured" && records::speed_cell(&empty) == "Not measured" && std::string(records::kNotMeasured) == "Not measured");
    // Beside the state of the model in use: "Ready · 8.4 tok/s", "Ready · testing speed", or nothing.
    CHECK(read && records::speed_mark(false, &*read) == " · 8.4 tok/s" && records::speed_mark(true, &*read) == " · testing speed" && records::speed_mark(false, &empty).empty() && records::speed_mark(false, nullptr).empty());
    // Test speed asks the same thing on every platform.
    CHECK(std::string(records::kSpeedPrompt) == "Write three short sentences about building a web page." && records::kSpeedTokens == 160);
    // Discover's line for a model whose file is here.
    ModelRecord used, once, timed;
    used.coding = {14, 11, 2, 1};
    used.speed = ModelRecord::Speed{131.3, ""};
    once.coding = {1, 1, 0, 0};
    timed.speed = ModelRecord::Speed{131.3, ""};
    CHECK(records::here(&used) == "11 of 14 runs finished, 131 tok/s." && records::here(&once) == "1 of 1 run finished." && records::here(&timed) == "131 tok/s.");
    CHECK(records::here(nullptr) == "Not used yet." && records::here(&empty) == "Not used yet." && read && records::here(&*read) == "2 of 3 runs finished, 8.4 tok/s.");

    // A run's last reply carries the speed its server reported into the record; one whose server said nothing keeps the last.
    Session session;
    session.turns.emplace_back();
    session.turns.back().tokens_per_second = 131.24;
    session.tokens_per_second = 999;  // the session's own number is an earlier reply's, and not this request's
    session.ending = RunEnding{"done", 1};
    const ModelRecord delta = records::from_turn(session, 0, 0, "Coder");
    CHECK(delta.speed && delta.speed->tokens_per_second == 131.2 && delta.coding.completed == 1);
    records::record_run(box.home, "coder.gguf", "Coder", session, 32768);
    session.turns.back().tokens_per_second = 0;
    CHECK(!records::from_turn(session, 0, 0, "Coder").speed);
    records::record_run(box.home, "coder.gguf", "Coder", session, 32768);
    kept = records::find("coder.gguf", box.home);
    CHECK(kept && kept->coding.runs == 2 && kept->coding.completed == 2 && kept->speed && kept->speed->tokens_per_second == 131.2);
    // The same through the agent, as the app and the command line both record a run.
    {
        const Workspace workspace(box.project.string());
        SessionStore store(box.home);
        Session asked = store.create(workspace.root(), Permission::Auto);
        ScriptedModel model;
        ModelReply fast = say("It adds two numbers.");
        fast.tokens_per_second = 44.44;
        model.replies = {fast};
        Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(asked, "What does calc.py do?");
        const std::optional<ModelRecord> record = records::find("scripted", box.home);
        CHECK(asked.tokens_per_second == 44.44 && record && record->coding.runs == 1 && record->speed && record->speed->tokens_per_second == 44.4);
    }
}

// The changes card (docs/design/thread-first.md §4): only a run that changed files gets one, its headline says where
// the changes stand, and nothing on it comes from a check.
static void test_changes_card() {
    const auto page_check = [](const std::string& page, const std::string& state, const std::string& result) {
        Activity activity;
        activity.tool = "check_page";
        activity.subject = page;
        activity.state = state;
        activity.result = result;
        return activity;
    };
    changes_card::RunFacts six;
    six.files = 6;
    six.added = 620;
    six.undecided = 6;

    // Review when done, nothing decided yet: Ready to review, with the files figure.
    Turn built;
    built.request = "Make each page feel like its part of the Earth, and make it fun";
    std::optional<changes_card::Card> card = changes_card::build(built, {}, six);
    CHECK(card && card->outcome == changes_card::Outcome::Ready && card->headline == "Ready to review" && card->count.empty() && card->primary &&
          card->actions == (std::vector<std::string>{"Review changes", "Keep all", "Undo all", "Commit…"}) && card->pose == "ready-to-review");
    CHECK(card->files == "6 files changed +620 −0" && changes_card::text(*card) == "Ready to review  ·  6 files changed +620 −0");
    // A changed page offers Open preview.
    changes_card::RunFacts paged = six;
    paged.page = "index.html";
    card = changes_card::build(built, {}, paged);
    CHECK(card && card->page == "index.html" && card->actions == (std::vector<std::string>{"Review changes", "Keep all", "Undo all", "Open preview", "Commit…"}));

    // A page the model checked itself is the page Open preview shows; how its check went changes nothing on the card.
    const std::vector<Activity> steps = {
        page_check("atmosphere.html", "failed", "FAILED: atmosphere.html\n1. click Next: FAILED (nothing on the page matches)"),
        page_check("index.html", "completed", "PASSED: index.html  ·  title: Earth\nWhat the page shows:\n  Home"),
    };
    card = changes_card::build(built, steps, six);
    CHECK(card && card->outcome == changes_card::Outcome::Ready && card->headline == "Ready to review" && card->page == "atmosphere.html" &&
          card->actions == (std::vector<std::string>{"Review changes", "Keep all", "Undo all", "Open preview", "Commit…"}));
    CHECK(changes_card::text(*card) == "Ready to review  ·  6 files changed +620 −0");

    // Keep automatically: "Kept N files" with See changes and Undo run.
    changes_card::RunFacts kept;
    kept.files = 2;
    kept.mode = "keep";
    kept.undecided = 2;
    card = changes_card::build(built, {}, kept);
    CHECK(card && card->outcome == changes_card::Outcome::Kept && card->headline == "Kept 2 files" && card->count.empty() && !card->primary && card->actions == (std::vector<std::string>{"See changes", "Undo run"}));
    // Review when done, every file decided: it reads as kept.
    changes_card::RunFacts decided;
    decided.files = 2;
    decided.kept = 1;
    decided.undone = 1;
    card = changes_card::build(built, {}, decided);
    CHECK(card && card->outcome == changes_card::Outcome::Kept && card->headline == "Kept 1 file");
    // An undone run says so, with no files figure and nothing to press.
    Turn undone = built;
    undone.undone = true;
    card = changes_card::build(undone, {}, six);
    CHECK(card && card->outcome == changes_card::Outcome::Undone && card->headline == "Run undone" && card->pose == "restored" && card->files.empty() && card->actions.empty());
    CHECK(changes_card::text(*card) == "Run undone\n  Its files were put back");
    // No files changed: no card, whatever the model's own checks said. The reply ends the turn.
    Turn answered;
    answered.request = "What does this do?";
    CHECK(!changes_card::build(answered, {}, changes_card::RunFacts{}));
    CHECK(!changes_card::build(answered, steps, changes_card::RunFacts{}));
    // A Plan request gets no card.
    changes_card::RunFacts asking = six;
    asking.ask_only = true;
    CHECK(!changes_card::build(answered, steps, asking));
}

// What older versions left behind: a saved session with results of checks Mason no longer runs still opens, and a
// swap of files that 2.13 to 2.21 did not finish is put right before the next request.
static void test_older_versions() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::Auto);
    Turn turn;
    turn.request = "Add a heading";
    turn.answer = "Added.";
    turn.caught = {{"loop", "", now_iso(), ""}};
    session.turns.push_back(turn);
    session.activities.push_back({"a0", "write_file", "index.html", "completed", ""});
    json saved = to_json(session);
    saved["ending"] = {{"code", "unverified"}, {"kept", 1}};
    saved["state"] = "Completed";
    saved["activities"][0]["verdict"] = "yes";
    saved["activities"][0]["judge"] = "judge.gguf";
    saved["activities"].push_back({{"id", "a1"}, {"tool", "visual_check"}, {"subject", "index.html"}, {"state", "completed"}, {"result", "Looks right"}});
    json& old = saved["turns"][0];
    old["plannedChecks"] = 2;
    old["lookedRight"] = {"index.html"};
    old["verification"] = {{"workflow", "verify"}, {"command", "make test"}, {"verdict", "passed"}, {"output", "ok"}, {"repairs", 0}, {"exitCode", 0}};
    old["checks"] = {{"results", json::array({{{"unit", 1}, {"feature", "Heading"}, {"kind", "browser_heading"}, {"path", "index.html"}, {"state", "passed"}}})}, {"unverified", {"make it calm"}}, {"repairs", 1}};
    old["testProof"] = {{"suites", json::array()}, {"verdict", "proven"}};
    old["caught"].push_back({{"kind", "visual_no"}, {"detail", "The page did not look right."}, {"at", now_iso()}});
    old["caught"].push_back({{"kind", "regression"}, {"detail", "A test broke."}, {"at", now_iso()}});
    const Session opened = session_from_json(saved);
    CHECK(opened.turns.size() == 1 && opened.turns[0].request == "Add a heading" && opened.turns[0].answer == "Added." && opened.activities.size() == 2 && opened.state == "Completed");
    CHECK(opened.turns[0].caught.size() == 1 && opened.turns[0].caught[0].kind == "loop");  // what those checks caught is not counted any more
    CHECK(opened.ending && !ending_style(opened.ending->code));  // an ending Mason no longer gives reads as the session's state
    const json again = to_json(opened);
    for (const char* gone : {"plannedChecks", "lookedRight", "verification", "checks", "testProof"}) CHECK(!again["turns"][0].contains(gone));
    CHECK(!again["activities"][0].contains("verdict") && !again["activities"][0].contains("judge"));

    // An interrupted swap: calc.py holds the code from before the change, and the record names both captures.
    const std::string before = "def add(a, b):\n    return a - b\n", after = "def add(a, b):\n    return a + b\n", note = "mine\n";
    const BlobStore blobs(box.home);
    const std::string key = sha256_hex(workspace.root()).substr(0, 24);
    const auto capture = [&](const std::string& id, const json& files) {
        fs::create_directories(box.home / "snapshots" / key);
        write_file_atomic(box.home / "snapshots" / key / (id + ".json"), json{{"files", files}}.dump());
    };
    capture("original", {{"calc.py", blobs.put(before)}, {"notes.txt", blobs.put("old\n")}});
    capture("changed", {{"calc.py", blobs.put(after)}, {"notes.txt", blobs.put("new\n")}, {"made.py", blobs.put("x = 1\n")}});
    fs::create_directories(box.home / "test-proof");
    const fs::path record = box.home / "test-proof" / (key + ".json");
    write_file_atomic(record, json{{"from", "original"}, {"after", "changed"}}.dump());
    box.write("calc.py", before);
    box.write("notes.txt", note);  // edited by the user since: left alone
    ScriptedModel model;
    model.replies = {say("Hello.")};
    Session next = store.create(workspace.root(), Permission::Auto);
    Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(next, "Hi");
    CHECK(box.read("calc.py") == after && box.read("made.py") == "x = 1\n" && box.read("notes.txt") == note && !fs::exists(record));
    CHECK(next.turns.back().changes.empty());  // putting the files right is not a change of this request
    // A record that cannot be read is removed and nothing is touched; with no record nothing happens.
    write_file_atomic(record, "not json");
    box.write("calc.py", before);
    CHECK(snapshot::finish_interrupted_swap(box.home, workspace).empty() && !fs::exists(record) && box.read("calc.py") == before);
    CHECK(snapshot::finish_interrupted_swap(box.home, workspace).empty());
    write_file_atomic(record, json{{"from", "original"}, {"after", "changed"}}.dump());
    fs::remove(box.project / "made.py");
    CHECK(snapshot::finish_interrupted_swap(box.home, workspace) == std::vector<std::string>{"notes.txt"} && box.read("calc.py") == after && fs::exists(box.project / "made.py"));
}

// Keeping and undoing (docs/design/thread-first.md §4): Keep, Keep all, Undo of a file, of one part and of a run, each
// leaving a file the user changed since alone; decisions saved with the session; and "When Mason changes files".
static void test_keep_and_undo() {
    Sandbox box;
    SessionStore store(box.home);
    Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
    const std::string before = "def add(a, b):\n    return a - b\n\n\n\n\n\ndef greet():\n    return 'hi'\n";
    const std::string after = "def add(a, b):\n    return a + b\n\n\n\n\n\ndef greet():\n    return 'hello'\n";
    box.write("calc.py", after);
    box.write("new.txt", "made by Mason\n");
    box.write("notes.md", "two\n");
    Turn first;
    first.request = "Fix add and greet, and make a note";
    first.changes = {FileChange{"calc.py", before, after}, FileChange{"new.txt", std::nullopt, "made by Mason\n"}};
    Turn second;
    second.request = "Rewrite the notes";
    second.changes = {FileChange{"notes.md", std::string("one\n"), "two\n"}};
    session.turns = {first, second};

    std::vector<keep::File> files = keep::files(session, box.home);
    CHECK(files.size() == 3 && files[0].path == "calc.py" && files[0].added == 2 && files[0].removed == 2 && files[1].created && files[0].state.empty());
    CHECK(keep::tally(files) == "0 kept · 0 undone · 3 to go. Nothing is final until you commit.");

    // Parts: two functions, each its own part with a header that says what it is.
    const std::vector<keep::Hunk> parts = keep::hunks(before, after);
    CHECK(parts.size() == 2 && parts[0].title == "Function add · line 2" && parts[1].title == "Function greet · line 9");

    // Keep marks the change decided and touches nothing.
    CHECK(keep::keep_file(session, box.home, "notes.md").ok() && box.read("notes.md") == "two\n");
    // Undo this part: only the greet part goes back.
    keep::Outcome done = keep::undo_part(session, box.home, "calc.py", 1);
    CHECK(done.ok() && box.read("calc.py") == "def add(a, b):\n    return a + b\n\n\n\n\n\ndef greet():\n    return 'hi'\n" && done.message == "Undid “Function greet” in calc.py.");
    files = keep::files(session, box.home);
    CHECK(files[0].added == 1 && keep::hunks(files[0].before, *files[0].after).size() == 1);
    // A file the user changed since is a conflict and is left alone, with a plain message.
    box.write("calc.py", "def add(a, b):\n    return 0\n");
    done = keep::undo_file(session, box.home, "calc.py");
    CHECK(!done.ok() && done.message == "calc.py changed after Mason edited it, so it was left alone." && box.read("calc.py") == "def add(a, b):\n    return 0\n");
    box.write("calc.py", *files[0].after);
    // Undo file puts it back as before the session; a file Mason created is removed.
    CHECK(keep::undo_file(session, box.home, "calc.py").ok() && box.read("calc.py") == before);
    CHECK(keep::undo_file(session, box.home, "new.txt").ok() && !fs::exists(box.project / "new.txt"));
    files = keep::files(session, box.home);
    CHECK(files[0].state == "undone" && files[1].state == "undone" && files[2].state == "kept");
    CHECK(keep::tally(files) == "1 kept · 2 undone · 0 to go. Nothing is final until you commit.");
    CHECK(!keep::has_review(session, box.home));

    // Decisions are saved with the session.
    session.changes_mode = "review";
    session.commit_after_run = true;
    const Session reread = session_from_json(to_json(session));
    CHECK(reread.decisions.size() == 3 && reread.changes_mode == "review" && reread.commit_after_run == std::optional<bool>(true));
    CHECK(keep::files(reread, box.home)[2].state == "kept");

    // A later change to a kept file asks again.
    Turn third;
    third.request = "Add three";
    third.changes = {FileChange{"notes.md", std::string("two\n"), "two\nthree\n"}};
    session.turns.push_back(third);
    box.write("notes.md", "two\nthree\n");
    CHECK(keep::files(session, box.home)[2].state.empty() && keep::has_review(session, box.home));
    CHECK(keep::keep_all(session, box.home).done == std::vector<std::string>{"notes.md"});

    // Undo run: the request-level undo for one run's card; a file changed since is left alone.
    box.write("notes.md", "two\nthree\nmine\n");
    done = keep::undo_run(session, box.home, session.turns.back().id);
    CHECK(!done.ok() && done.conflicts == std::vector<std::string>{"notes.md"} && session.turns.back().undone && box.read("notes.md") == "two\nthree\nmine\n");
    box.write("notes.md", "two\n");
    done = keep::undo_run(session, box.home, session.turns[1].id);
    CHECK(done.ok() && box.read("notes.md") == "one\n" && session.turns[1].undone && done.message == "Undid the run: put back 1 file.");

    // Review changes when done: Review and Keep are the switch and leave the level alone; Ask (the older word) is the
    // Ask before changes level.
    Session other = store.create(box.project.string(), Permission::ReviewEdits);
    CHECK(keep::mode_of(other, box.home) == keep::Mode::Ask && access_tools::review_when_done(other, box.home));
    // A session that never chose follows the Settings default, whatever its level.
    keep::save_defaults(box.home, keep::Defaults{keep::Mode::Keep, false});
    CHECK(!access_tools::review_when_done(other, box.home));
    other.changes_mode = "review";
    CHECK(access_tools::review_when_done(other, box.home));
    other.changes_mode.clear();
    keep::save_defaults(box.home, keep::Defaults{});
    keep::set_mode(other, keep::Mode::Keep);
    CHECK(other.permission == Permission::ReviewEdits && keep::mode_of(other, box.home) == keep::Mode::Keep && !access_tools::review_when_done(other, box.home));
    other.permission = Permission::Auto;
    keep::set_mode(other, keep::Mode::Review);
    CHECK(other.permission == Permission::Auto && access_tools::review_when_done(other, box.home));
    keep::set_mode(other, keep::Mode::Ask);
    CHECK(other.permission == Permission::ReviewEdits);
    access_tools::set_review_when_done(other, false);
    CHECK(other.changes_mode == "keep" && other.permission == Permission::ReviewEdits);
    // The default comes from Settings.
    keep::save_defaults(box.home, {keep::Mode::Keep, true});
    Session fresh = store.create(box.project.string(), Permission::WorkspaceEdits);
    CHECK(keep::mode_of(fresh, box.home) == keep::Mode::Keep && keep::commits(fresh, box.home));
    // The CLI's /changes.
    CHECK(keep::command("review", fresh, box.home) == "Review changes when done: on. Edits land, then you keep or undo each file." && fresh.changes_mode == "review");
    CHECK(fresh.permission == Permission::WorkspaceEdits);
    CHECK(keep::command("keep", fresh, box.home).rfind("Review changes when done: off.", 0) == 0 && fresh.changes_mode == "keep");
    CHECK(keep::command("", fresh, box.home).rfind("Review changes when done: off · Also commit after each run: on\n", 0) == 0);
    CHECK(keep::command("commit off", fresh, box.home) == "Also commit after each run: off." && !keep::commits(fresh, box.home));
    CHECK(keep::command("nonsense words here", fresh, box.home) == keep::kHelp);
    CHECK(keep::command("", session, box.home).find("Nothing is final until you commit.") != std::string::npos);

    // Through the agent: the turn says when it started and ended, and "Also commit after each run" commits.
    if (shell::run("git --version", Workspace(box.project.string()), false, 10).exit_code == 0) {
        Sandbox repo;
        shell::run("git init -q && git -c user.email=t@t -c user.name=t commit -q --allow-empty -m start", Workspace(repo.project.string()), false, 20);
        shell::run("git config user.email t@t && git config user.name t", Workspace(repo.project.string()), false, 20);
        SessionStore repo_store(repo.home);
        Session malformed = repo_store.create(repo.project.string(), Permission::WorkspaceEdits);
        malformed.commit_after_run = true;
        ScriptedModel invalid;
        invalid.replies = {call("write_file", {{"path", "broken.json"}, {"content", "{"}}), say("Done."), say("Still broken.")};
        Agent(repo_store, invalid, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(malformed, "Write a result");
        CHECK(malformed.verification == "Invalid JSON after editing: broken.json" && finished_note(malformed) == "Not committed: a JSON file the run changed can't be read.");
        CHECK(shell::run("git rev-list --count HEAD", Workspace(repo.project.string()), false, 20).output.find("1") == 0);
        Session committing = repo_store.create(repo.project.string(), Permission::WorkspaceEdits);
        committing.commit_after_run = true;
        ScriptedModel model;
        model.replies = {call("write_file", {{"path", "hello.txt"}, {"content", "hello\n"}}), say("Done.")};
        Agent(repo_store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(committing, "Say hello in a file");
        const CommandResult log = shell::run("git log --oneline -1 --name-only", Workspace(repo.project.string()), false, 20);
        // The message comes from the run's answer and files (agent-loop.md §10): "Done." says too little, so the files.
        CHECK(log.output.find("Add hello.txt") != std::string::npos && log.output.find("hello.txt") != std::string::npos);
        CHECK(!committing.turns.back().started.empty() && !committing.turns.back().finished.empty());
        const Workspace project(repo.project.string());
        trust::accept(project.root(), repo.home);
        policies::command("hooks on", project, repo.home);
        for (const auto& [command, expected] : std::vector<std::pair<std::string, std::string>>{
                 {"exit 1", "failed"}, {"touch side.txt", "stale or incomplete"}, {"true", "passed"}}) {
            repo.write("mason.workflows.json", json{{"version", 1}, {"workflows", {{"gate", {
                {"executable", "sh"}, {"arguments", {"-c", command}}, {"beforeVerify", true}}}}}}.dump());
            Session run = repo_store.create(project.root(), Permission::Auto);
            run.commit_after_run = true;
            ScriptedModel author;
            author.replies = {call("write_file", {{"path", expected + ".txt"}, {"content", "result"}}), say("Done."), say("Still broken.")};
            Agent agent(repo_store, author, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
            agent.set_hooks_need_sandbox(false);
            agent.run(run, "Write a result");
            CHECK(run.state == "Completed" && run.verification == "Project verification " + expected);
            CHECK(finished_note(run) == (expected == "failed" ? "Not committed: the project's check did not pass." : expected == "passed" ? "Committed 1 file." : "Not committed: files changed after the project's check."));
            CHECK(trim(shell::run("git rev-list --count HEAD", project, false, 10).output) == (expected == "passed" ? "3" : "2"));
        }
    }
}

/// A small HTTP server on 127.0.0.1 whose handler sees each whole request (head and body) and writes the raw reply.
/// The reply goes out in 16 KB pieces, `pause_ms` apart, so a test can stop a download part way.
struct RawHttp {
    struct Reply {
        std::string raw;
        /// Close the connection after this many bytes of the reply (a dropped connection); npos sends it all.
        size_t cut = std::string::npos;
    };
    using Handler = std::function<Reply(const std::string& request)>;
    int listener = -1, port = 0;
    std::atomic<bool> stopping{false};
    std::atomic<int> pause_ms{0};
    std::mutex lock;
    std::vector<std::string> seen;
    Handler handler;
    std::thread thread;
    explicit RawHttp(Handler answer) : handler(std::move(answer)) {
        listener = ::socket(AF_INET, SOCK_STREAM, 0);
        const int yes = 1;
        ::setsockopt(listener, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof yes);
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        ::bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof address);
        ::listen(listener, 16);
        socklen_t length = sizeof address;
        ::getsockname(listener, reinterpret_cast<sockaddr*>(&address), &length);
        port = ntohs(address.sin_port);
        thread = std::thread([this] {
            while (!stopping) {
                pollfd ready{listener, POLLIN, 0};
                if (::poll(&ready, 1, 50) <= 0) continue;
                const int client = ::accept(listener, nullptr, nullptr);
                if (client >= 0) serve(client);
            }
        });
    }
    void serve(int client) {
        std::string request;
        char buffer[4096];
        while (request.find("\r\n\r\n") == std::string::npos) {
            const ssize_t count = ::recv(client, buffer, sizeof buffer, 0);
            if (count <= 0) break;
            request.append(buffer, static_cast<size_t>(count));
        }
        const size_t head_end = request.find("\r\n\r\n");
        size_t length = 0;
        if (const size_t at = to_lower(request).find("content-length:"); at != std::string::npos && at < head_end) length = std::stoul(request.substr(at + 15));
        while (head_end != std::string::npos && request.size() < head_end + 4 + length) {
            const ssize_t count = ::recv(client, buffer, sizeof buffer, 0);
            if (count <= 0) break;
            request.append(buffer, static_cast<size_t>(count));
        }
        {
            std::lock_guard<std::mutex> hold(lock);
            seen.push_back(request);
        }
        const Reply reply = handler(request);
        const size_t end = std::min(reply.raw.size(), reply.cut);
        for (size_t at = 0; at < end && !stopping;) {
            const size_t piece = std::min<size_t>(16384, end - at);
            const ssize_t sent = ::send(client, reply.raw.data() + at, piece, MSG_NOSIGNAL);
            if (sent <= 0) break;
            at += static_cast<size_t>(sent);
            if (pause_ms > 0) std::this_thread::sleep_for(std::chrono::milliseconds(pause_ms.load()));
        }
        ::close(client);
    }
    std::vector<std::string> requests() {
        std::lock_guard<std::mutex> hold(lock);
        return seen;
    }
    void clear() {
        std::lock_guard<std::mutex> hold(lock);
        seen.clear();
    }
    std::string url() const { return "http://127.0.0.1:" + std::to_string(port) + "/"; }
    ~RawHttp() {
        stopping = true;
        thread.join();
        ::close(listener);
    }
};

/// A header's value in a raw request, or empty.
static std::string request_header(const std::string& request, const std::string& name) {
    const std::string lowered = to_lower(request), wanted = "\r\n" + to_lower(name) + ":";
    const size_t at = lowered.find(wanted);
    if (at == std::string::npos) return "";
    const size_t end = request.find("\r\n", at + wanted.size());
    return trim(request.substr(at + wanted.size(), end - at - wanted.size()));
}

/// Pause and resume for model downloads: Range honoured, ignored or answered for another file; the hash over a resumed
/// file; pause and cancel asked from another window; a paused download kept across a restart.
static void test_resumable_downloads() {
    Sandbox box;
    setenv("MASON_DATA_HOME", (box.base / "data").c_str(), 1);
    const fs::path home = box.base / "data";
    // The published file: 600 KB of known bytes, and its SHA-256.
    std::string content(600 * 1024, '\0');
    for (size_t i = 0; i < content.size(); i++) content[i] = static_cast<char>((i * 31 + i / 977) & 0xff);
    Sha256 whole;
    whole.update(content.data(), content.size());
    const std::string revision(40, 'a');
    HubRepository repository;
    repository.id = "owner/Coder-GGUF";
    repository.revision = revision;
    repository.pipeline_tag = "text-generation";
    const HubBuild build{"Coder-Q4_K_M.gguf", static_cast<int64_t>(content.size()), whole.hex()};
    const fs::path target = downloads::target_of(repository.id, build), partial = downloads::partial_of(repository.id, build);
    CHECK(target.parent_path() == home / "Models" / "owner--Coder-GGUF" && partial.filename() == "Coder-Q4_K_M.gguf.partial");

    // How the server answers: "cut" drops the connection after 200 KB and doesn't answer after that, "range" honours
    // Range, "ignore" always sends the whole file, "other" answers the range for a file with another ETag.
    std::string mode = "cut";
    std::mutex mode_lock;
    std::string etag = "\"abc123\"";
    RawHttp server([&](const std::string& request) {
        std::string how, tag;
        {
            std::lock_guard<std::mutex> hold(mode_lock);
            how = mode;
            tag = etag;
        }
        const std::string path = request.substr(request.find(' ') + 1, request.find(' ', request.find(' ') + 1) - request.find(' ') - 1);
        if (path != "/owner/Coder-GGUF/resolve/" + revision + "/Coder-Q4_K_M.gguf") return RawHttp::Reply{"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"};
        const std::string range = request_header(request, "Range");
        size_t from = 0;
        if (!range.empty() && how != "ignore" && how != "cut") from = std::stoul(range.substr(range.find('=') + 1));
        if (from > 0) {
            const std::string body = content.substr(from);
            const std::string sent_tag = how == "other" ? "\"changed999\"" : tag;
            return RawHttp::Reply{"HTTP/1.1 206 Partial Content\r\nETag: " + sent_tag + "\r\nContent-Range: bytes " + std::to_string(from) + "-" + std::to_string(content.size() - 1) + "/" +
                                  std::to_string(content.size()) + "\r\nContent-Length: " + std::to_string(body.size()) + "\r\nConnection: close\r\n\r\n" + body};
        }
        RawHttp::Reply reply{"HTTP/1.1 200 OK\r\nETag: " + tag + "\r\nContent-Length: " + std::to_string(content.size()) + "\r\nConnection: close\r\n\r\n" + content};
        if (how == "cut") reply.cut = range.empty() ? reply.raw.find("\r\n\r\n") + 4 + 200 * 1024 : 0;
        return reply;
    });
    const downloads::Source source{server.url(), {"127.0.0.1"}, [] {}};
    const auto set_mode = [&](const std::string& how) {
        std::lock_guard<std::mutex> hold(mode_lock);
        mode = how;
    };
    const auto ranges = [&] {
        std::vector<std::string> found;
        for (const std::string& request : server.requests()) found.push_back(request_header(request, "Range") + "|" + request_header(request, "If-Range"));
        return found;
    };
    const UnfinishedDownload job = downloads::prepare(repository, build, std::nullopt, true);
    CHECK(job.name == "Coder Q4_K_M" && job.key() == "owner/Coder-GGUF/Coder-Q4_K_M.gguf" && job.total() == static_cast<int64_t>(content.size()));

    // A dropped connection pauses the download and keeps the bytes it had, with the ETag they came with.
    {
        bool paused = false;
        try {
            downloads::run(job, nullptr, nullptr, home, source);
        } catch (const DownloadPaused& stopped) {
            paused = std::string(stopped.what()) == "Connection lost. What is here so far is kept.";
        }
        CHECK(paused);
        std::error_code ignored;
        CHECK(fs::file_size(partial, ignored) == 200 * 1024 && !fs::exists(target));
        const json meta = json::parse(read_file(fs::path(partial.string() + ".json")));
        CHECK(meta["etag"] == "\"abc123\"" && meta["revision"] == revision && meta["sha256"] == whole.hex() && meta["repository"] == repository.id && meta["file"] == build.file && meta["bytes"] == build.bytes);
        // It is on the list, not running: what a restart finds and shows as paused.
        const std::vector<UnfinishedDownload> listed = downloads::unfinished(home);
        CHECK(listed.size() == 1 && listed[0].key() == job.key() && !listed[0].running() && listed[0].pid == 0 && listed[0].done() == 200 * 1024 && listed[0].use_after);
        CHECK(listed[0].repository.revision == revision && listed[0].repository.pipeline_tag == "text-generation" && listed[0].files[0].sha256 == whole.hex());
        // It stopped by itself, so it needs attention and says why; a pause asked for has no problem.
        CHECK(!listed[0].problem.empty() && !downloads::complete(listed[0]) && downloads::prune(home) == 0 && downloads::unfinished(home).size() == 1);
        CHECK(downloads::find("coder q4", home).has_value() && !downloads::find("nothing like it", home).has_value());
    }

    // Range honoured: only the rest is asked for (with If-Range), appended, and the hash covers the whole file.
    server.clear();
    set_mode("range");
    {
        int64_t last_done = 0;
        const fs::path file = downloads::run(downloads::unfinished(home).front(), [&](int64_t done, int64_t) { last_done = done; }, nullptr, home, source);
        CHECK(file == target && read_file(target) == content && !fs::exists(partial) && !fs::exists(fs::path(partial.string() + ".json")));
        CHECK(ranges() == std::vector<std::string>{"bytes=204800-|\"abc123\""});
        CHECK(last_done == static_cast<int64_t>(content.size()) && downloads::unfinished(home).empty());
        // The card is kept with the finished download, as before.
        CHECK(abilities::card_of(target, home).has_value() && abilities::card_of(target, home)->first == "text-generation");
    }

    // The hash really covers the bytes that were already there: a resumed file whose first part is wrong is discarded.
    std::error_code ignored;
    fs::remove(target, ignored);
    set_mode("cut");
    CHECK_THROWS(downloads::fetch_file(repository, build, nullptr, nullptr, source));
    {
        std::string kept = read_file(partial);
        kept[10] = static_cast<char>(kept[10] ^ 0x5a);
        std::ofstream(partial, std::ios::binary | std::ios::trunc) << kept;
    }
    set_mode("range");
    {
        bool mismatch = false;
        try {
            downloads::fetch_file(repository, build, nullptr, nullptr, source);
        } catch (const Error& error) {
            mismatch = std::string(error.what()).find("didn't match the published file") != std::string::npos;
        }
        CHECK(mismatch && !fs::exists(partial) && !fs::exists(target));
    }

    // Range ignored: the server sends the whole file, so the bytes on disk are dropped and it starts again.
    set_mode("cut");
    CHECK_THROWS(downloads::fetch_file(repository, build, nullptr, nullptr, source));
    server.clear();
    set_mode("ignore");
    {
        DownloadResult result;
        const fs::path file = downloads::fetch_file(repository, build, nullptr, nullptr, source, &result);
        CHECK(file == target && read_file(target) == content && result.restarted && !result.resumed && result.sha256 == whole.hex());
        CHECK(ranges() == std::vector<std::string>{"bytes=204800-|\"abc123\""});
    }

    // The remote changed: the rest comes with another ETag, so it starts again from nothing.
    fs::remove(target, ignored);
    set_mode("cut");
    CHECK_THROWS(downloads::fetch_file(repository, build, nullptr, nullptr, source));
    server.clear();
    set_mode("other");
    {
        DownloadResult result;
        downloads::fetch_file(repository, build, nullptr, nullptr, source, &result);
        CHECK(read_file(target) == content && result.restarted && !result.resumed);
        CHECK(ranges() == (std::vector<std::string>{"bytes=204800-|\"abc123\"", "|"}));
    }

    // A new revision of the repository: the partial file is of the old one, so no range is asked for at all.
    fs::remove(target, ignored);
    set_mode("cut");
    CHECK_THROWS(downloads::fetch_file(repository, build, nullptr, nullptr, source));
    HubRepository newer = repository;
    newer.revision = std::string(40, 'b');
    {
        json meta = json::parse(read_file(fs::path(partial.string() + ".json")));
        CHECK(meta["revision"] == revision);
    }
    server.clear();
    set_mode("range");
    CHECK_THROWS(downloads::fetch_file(newer, build, nullptr, nullptr, source));  // the test server only has the old revision
    CHECK(ranges() == std::vector<std::string>{"|"} && !fs::exists(partial));

    // A partial file that is already whole needs no request, only its hash.
    fs::remove(target, ignored);
    fs::create_directories(partial.parent_path());
    std::ofstream(partial, std::ios::binary) << content;
    write_file_atomic(fs::path(partial.string() + ".json"), json{{"repository", repository.id}, {"file", build.file}, {"revision", revision}, {"sha256", whole.hex()}, {"bytes", build.bytes}, {"etag", ""}}.dump());
    server.clear();
    {
        DownloadResult result;
        downloads::fetch_file(repository, build, nullptr, nullptr, source, &result);
        CHECK(result.resumed && server.requests().empty() && read_file(target) == content);
    }

    // Pause asked from another window: the running download stops within a second and keeps its bytes.
    fs::remove(target, ignored);
    set_mode("range");
    server.pause_ms = 60;
    {
        std::atomic<bool> ended{false};
        std::string outcome;
        std::thread worker([&] {
            try {
                downloads::run(job, nullptr, nullptr, home, source);
                outcome = "finished";
            } catch (const DownloadPaused&) {
                outcome = "paused";
            } catch (const Cancelled&) {
                outcome = "cancelled";
            } catch (const std::exception& error) {
                outcome = error.what();
            }
            ended = true;
        });
        for (int waited = 0; waited < 100 && (downloads::unfinished(home).empty() || !downloads::unfinished(home).front().running() || downloads::unfinished(home).front().done() == 0); waited++) {
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
        }
        CHECK(downloads::unfinished(home).size() == 1 && downloads::unfinished(home).front().running());
        CHECK(downloads::request_stop(job.key(), "pause", home));
        worker.join();
        CHECK(outcome == "paused" && ended);
        const std::vector<UnfinishedDownload> listed = downloads::unfinished(home);
        CHECK(listed.size() == 1 && !listed[0].running() && listed[0].done() > 0 && listed[0].done() < static_cast<int64_t>(content.size()) && fs::exists(partial));
    }

    // Cancel asked while it runs: it stops and the partial file is deleted.
    {
        std::string outcome;
        std::thread worker([&] {
            try {
                downloads::run(downloads::unfinished(home).front(), nullptr, nullptr, home, source);
                outcome = "finished";
            } catch (const DownloadPaused&) {
                outcome = "paused";
            } catch (const Cancelled&) {
                outcome = "cancelled";
            }
        });
        for (int waited = 0; waited < 100 && (downloads::unfinished(home).empty() || !downloads::unfinished(home).front().running()); waited++) std::this_thread::sleep_for(std::chrono::milliseconds(20));
        CHECK(downloads::request_stop(job.key(), "cancel", home));
        worker.join();
        CHECK(outcome == "cancelled" && downloads::unfinished(home).empty() && !fs::exists(partial) && !fs::exists(fs::path(partial.string() + ".json")) && !fs::exists(target));
    }
    server.pause_ms = 0;

    // Cancel of a paused download deletes its partial file at once; the app's Esc (a plain cancel token) only pauses.
    set_mode("cut");
    CHECK_THROWS(downloads::run(job, nullptr, nullptr, home, source));
    CHECK(fs::exists(partial) && downloads::unfinished(home).size() == 1);
    CHECK(downloads::request_stop(job.key(), "cancel", home) && !fs::exists(partial) && downloads::unfinished(home).empty());
    CHECK(!downloads::request_stop(job.key(), "pause", home));
    const CancelToken stopped = make_cancel();
    stopped->store(true);
    {
        bool paused = false;
        try {
            downloads::run(job, nullptr, stopped, home, source);
        } catch (const DownloadPaused&) {
            paused = true;
        }
        CHECK(paused && downloads::unfinished(home).size() == 1 && downloads::unfinished(home).front().pid == 0 && downloads::unfinished(home).front().problem.empty());
        downloads::discard(downloads::unfinished(home).front(), home);
    }

    // A download whose process is gone (Mason quit or crashed) counts as paused, not running.
    {
        const pid_t child = ::fork();
        if (child == 0) ::_exit(0);
        ::waitpid(child, nullptr, 0);
        UnfinishedDownload left = job;
        left.pid = static_cast<int>(child);
        downloads::remember(left, home);
        CHECK(downloads::unfinished(home).size() == 1 && !downloads::unfinished(home).front().running());
        // And the finished downloads beside it in model-downloads.json are kept.
        CHECK(json::parse(read_file(home / "model-downloads.json")).contains("downloads"));
        downloads::forget(left.key(), home);
        CHECK(downloads::unfinished(home).empty());
    }

    // One whose files are all in place has nothing left to fetch: it leaves the list. A model moved to the Trash from
    // the Library takes its download with it.
    {
        fs::create_directories(target.parent_path());
        std::ofstream(target, std::ios::binary | std::ios::trunc) << content;
        UnfinishedDownload left = job;
        left.pid = 0;
        downloads::remember(left, home);
        CHECK(downloads::complete(left) && downloads::prune(home) == 1 && downloads::unfinished(home).empty());
        fs::remove(target, ignored);
        downloads::remember(left, home);
        CHECK(!downloads::complete(left) && downloads::prune(home) == 0 && downloads::unfinished(home).size() == 1);
        CHECK(downloads::forget_files({fs::path("/elsewhere/model.gguf")}, home) == 0 && downloads::unfinished(home).size() == 1);
        CHECK(downloads::forget_files({target}, home) == 1 && downloads::unfinished(home).empty());
    }

    // The Downloads button and popover: running first, then needing attention, then paused, then one just finished.
    {
        UnfinishedDownload paused_one = job, stuck = job, stuck_two = job;
        paused_one.name = "A Q4_0";
        stuck.name = "B Q8_0";
        stuck.problem = "The connection dropped.";
        stuck_two.name = "C BF16";
        stuck_two.problem = "The file didn't match.";
        const std::vector<UnfinishedDownload> order = downloads::in_list_order({paused_one, stuck, stuck_two});
        CHECK(order.size() == 3 && order[0].name == "B Q8_0" && order[1].name == "C BF16" && order[2].name == "A Q4_0");
        CHECK(downloads::button_text("Coder Q4_K_M", 42, {paused_one, stuck}, "") == "Downloading Coder Q4_K_M · 42% · +2 more");
        CHECK(downloads::button_text("Coder Q4_K_M", 42, {}, "Other") == "Downloading Coder Q4_K_M · 42%");
        CHECK(downloads::button_text("", 0, {paused_one, stuck}, "Ready one") == "Downloads · 1 needs attention");
        CHECK(downloads::button_text("", 0, {stuck, stuck_two, paused_one}, "") == "Downloads · 2 need attention");
        CHECK(downloads::button_text("", 0, {paused_one, paused_one}, "Ready one") == "Downloads · 2 paused");
        CHECK(downloads::button_text("", 0, {}, "Coder Q4_K_M") == "Ready · Coder Q4_K_M" && downloads::button_text("", 0, {}, "").empty());
    }

    // Only Hugging Face hosts, as before: a test server is reached only when it is named outright.
    CHECK_THROWS(downloads::fetch_file(repository, build, nullptr, nullptr, downloads::Source{server.url(), {"huggingface.co", "hf.co"}, [] {}}));
}

/// Auto on a model that says it thinks: it thinks for planning only, decided per request, not by a server setting.
static void test_thinking_for_planning() {
    Sandbox box;
    setenv("MASON_DATA_HOME", (box.base / "data").c_str(), 1);
    std::vector<json> bodies;
    std::mutex lock;
    RawHttp server([&](const std::string& request) {
        const size_t head_end = request.find("\r\n\r\n");
        {
            std::lock_guard<std::mutex> hold(lock);
            bodies.push_back(json::parse(request.substr(head_end + 4), nullptr, false));
        }
        const std::string body = "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        return RawHttp::Reply{"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: " + std::to_string(body.size()) + "\r\nConnection: close\r\n\r\n" + body};
    });
    const std::vector<ToolSpec> tools = {{"read_file", "Read a file", json{{"type", "object"}, {"properties", json::object()}}}};
    // The first call of a request ends with the user's words; a tool-call step ends with a tool result.
    const std::vector<ChatMessage> first = {{"user", "hello", {}, ""}};
    ChatMessage asked{"assistant", "", {}, ""};
    asked.tool_calls.push_back({"call_1", "read_file", "{}"});
    const std::vector<ChatMessage> step = {{"user", "hello", {}, ""}, asked, {"tool", "the file", {}, "call_1"}};
    OpenAIClient client({server.url(), "coder", ""});
    client.add_extra_body({{"chat_template_kwargs", {{"keep", 1}}}, {"temperature", 0.2}});
    Agent::apply_thinking("", true, false, client);
    CHECK(client.thinking_for_planning());
    // Planning: the first call of the request thinks, with the tools offered all the same.
    client.complete(first, tools, nullptr, nullptr);
    // A tool-call step: no thinking, said in this request alone.
    client.complete(step, tools, nullptr, nullptr);
    // Mason's own planning call thinks even when it follows a tool result.
    {
        const PlanningCall planning;
        CHECK(in_planning_call());
        client.complete(step, {}, nullptr, nullptr);
    }
    CHECK(!in_planning_call());
    CHECK(bodies.size() == 3);
    if (bodies.size() == 3) {
        CHECK(bodies[0]["chat_template_kwargs"]["enable_thinking"] == true && bodies[0].contains("tools"));
        CHECK(bodies[1]["chat_template_kwargs"]["enable_thinking"] == false && bodies[1].contains("tools"));
        CHECK(bodies[2]["chat_template_kwargs"]["enable_thinking"] == true);
        // Other template arguments and generation settings stay as they were; nothing else about thinking is added.
        CHECK(bodies[0]["chat_template_kwargs"]["keep"] == 1 && bodies[1]["chat_template_kwargs"]["keep"] == 1 && bodies[1]["temperature"] == 0.2);
        CHECK(!bodies[1].contains("reasoning_effort") && !bodies[1].contains("thinking_budget_tokens"));
    }
    // Auto in Plan, and on a model that doesn't say it thinks, sends nothing; Off turns it off on every request; a
    // session's own level replaces planning-only.
    bodies.clear();
    OpenAIClient always({server.url(), "coder", ""});
    Agent::apply_thinking("", true, true, always);
    always.complete(step, tools, nullptr, nullptr);
    OpenAIClient never({server.url(), "coder", ""});
    Agent::apply_thinking("off", true, false, never);
    never.complete(first, tools, nullptr, nullptr);
    OpenAIClient hard({server.url(), "coder", ""});
    Agent::apply_thinking("high", true, false, hard);
    hard.complete(step, tools, nullptr, nullptr);
    Agent::apply_thinking("", true, false, always);
    Agent::apply_thinking("off", true, false, always);
    {
        const PlanningCall planning;
        always.complete(first, {}, nullptr, nullptr);
    }
    CHECK(bodies.size() == 4 && !bodies[0].contains("chat_template_kwargs") && bodies[1]["chat_template_kwargs"]["enable_thinking"] == false && bodies[1]["thinking_budget_tokens"] == 0 &&
          bodies[2]["chat_template_kwargs"]["enable_thinking"] == true && bodies[2]["thinking_budget_tokens"] == 8192 && bodies[3]["chat_template_kwargs"]["enable_thinking"] == false && !always.thinking_for_planning());
    OpenAIClient untouched({server.url(), "coder", ""});
    Agent::apply_thinking("", false, false, untouched);
    CHECK(!untouched.thinking_for_planning() && !untouched.extra_body().contains("chat_template_kwargs"));
    unsetenv("MASON_DATA_HOME");
}

/// A "New session" left without a request has no row in the sidebar once its screen is left.
static void test_draft_session_row() {
    Sandbox box;
    SessionStore store(box.home);
    Session fresh = store.create(box.project.string());
    CHECK(untouched(fresh));
    // Open on the session screen: listed. Another session open, or another screen (Models, Settings): not listed.
    CHECK(listed_in_sidebar(fresh, fresh.id) && !listed_in_sidebar(fresh, "") && !listed_in_sidebar(fresh, "another"));
    // It stays on disk, so New session in the same project opens it again.
    CHECK(SessionStore(box.home).sessions().size() == 1);
    // Anything at all happens in it, and it is listed like every other session.
    Session asked = fresh;
    asked.turns.push_back(Turn{});
    CHECK(!untouched(asked) && listed_in_sidebar(asked, ""));
    Session renamed = fresh;
    renamed.title = "Cart bug";
    CHECK(!untouched(renamed) && listed_in_sidebar(renamed, ""));
    Session queued = fresh;
    queued.pending_input.push_back(FollowUp{});
    CHECK(listed_in_sidebar(queued, ""));
    Session commented = fresh;
    commented.comments.push_back(ReviewComment{});
    CHECK(listed_in_sidebar(commented, ""));
    // A background run is listed under the project it came from even before its first request.
    Session background = fresh;
    background.project = "/somewhere/else";
    CHECK(listed_in_sidebar(background, ""));
}

/// A streaming OpenAI-compatible server on 127.0.0.1 that writes each server-sent event on its own, `gap_ms` apart, and
/// notes when each one left, so a test can tell what the client saw before the stream ended.
struct PacedSse {
    int listener = -1, port = 0;
    std::vector<std::string> events;
    int gap_ms = 40;
    std::vector<std::chrono::steady_clock::time_point> sent;
    std::thread thread;
    explicit PacedSse(std::vector<std::string> lines, int gap) : events(std::move(lines)), gap_ms(gap) {
        listener = ::socket(AF_INET, SOCK_STREAM, 0);
        const int yes = 1;
        ::setsockopt(listener, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof yes);
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        ::bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof address);
        ::listen(listener, 4);
        socklen_t length = sizeof address;
        ::getsockname(listener, reinterpret_cast<sockaddr*>(&address), &length);
        port = ntohs(address.sin_port);
        thread = std::thread([this] {
            pollfd ready{listener, POLLIN, 0};
            if (::poll(&ready, 1, 5000) <= 0) return;
            const int client = ::accept(listener, nullptr, nullptr);
            if (client < 0) return;
            std::string request;
            char buffer[4096];
            while (request.find("\r\n\r\n") == std::string::npos) {
                const ssize_t count = ::recv(client, buffer, sizeof buffer, 0);
                if (count <= 0) break;
                request.append(buffer, static_cast<size_t>(count));
            }
            const std::string head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n";
            ::send(client, head.data(), head.size(), MSG_NOSIGNAL);
            for (const std::string& event : events) {
                std::this_thread::sleep_for(std::chrono::milliseconds(gap_ms));
                const std::string line = "data: " + event + "\n\n";
                ::send(client, line.data(), line.size(), MSG_NOSIGNAL);
                sent.push_back(std::chrono::steady_clock::now());
            }
            ::shutdown(client, SHUT_RDWR);
            ::close(client);
        });
    }
    std::string url() const { return "http://127.0.0.1:" + std::to_string(port) + "/"; }
    ~PacedSse() {
        if (thread.joinable()) thread.join();
        ::close(listener);
    }
};

/// Live runs (docs/design/live-runs.md): thinking, tool calls and text stream as they arrive, the text before a tool call
/// stays, and the terminal gets the answer line by line.
/// A session of three requests for the rewind and Changes tests: the first builds the site, the second makes the
/// slider bigger, the third makes the button green and adds a note. Each has its messages and one step.
static Session three_turns(SessionStore& store, const Sandbox& box) {
    Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
    box.write("index.html", "<h1>Hi</h1>\n<input>\n");
    box.write("style.css", "a{color:green}\n");
    box.write("notes.md", "green\n");
    Turn first, second, third;
    first.request = "Build the site";
    first.answer = "Built it.";
    first.changes = {FileChange{"index.html", std::nullopt, "<h1>Hi</h1>\n"}, FileChange{"style.css", std::nullopt, "a{}\n"}};
    first.first_activity = 0;
    second.request = "Make the slider bigger";
    second.answer = "Bigger now.";
    second.changes = {FileChange{"index.html", std::string("<h1>Hi</h1>\n"), "<h1>Hi</h1>\n<input>\n"}};
    second.first_activity = 1;
    third.request = "Make the button green";
    third.answer = "Green now.";
    third.changes = {FileChange{"style.css", std::string("a{}\n"), "a{color:green}\n"}, FileChange{"notes.md", std::nullopt, "green\n"}};
    third.first_activity = 2;
    session.turns = {first, second, third};
    const auto message = [](const std::string& role, const std::string& content) {
        ChatMessage made;
        made.role = role;
        made.content = content;
        return made;
    };
    session.messages = {message("system", "You are Mason.")};
    for (const Turn& turn : session.turns) {
        session.messages.push_back(message("user", turn.request));
        session.messages.push_back(message("assistant", turn.answer));
        Activity step;
        step.tool = "write_file";
        step.subject = turn.changes.front().path;
        step.state = "completed";
        session.activities.push_back(step);
    }
    return session;
}

/// Rewind to here (docs/design/steps-and-rewind.md §4): files only, conversation only and both, on three requests;
/// a file changed by hand since is left alone and named; the CLI's list and its words.
static void test_rewind() {
    {
        // The plan the dialog shows for rewinding to before the second request.
        Sandbox box;
        SessionStore store(box.home);
        Session session = three_turns(store, box);
        const std::optional<keep::RewindPlan> plan = keep::rewind_plan(session, box.home, 1);
        CHECK(plan && plan->replies == 2 && plan->files.size() == 3 && plan->request == "Make the slider bigger");
        CHECK(plan && plan->quote == "“Make the slider bigger” and everything after it.");
        CHECK(plan && plan->detail(keep::Rewind::Both) == "Undo 3 files and remove 2 replies");
        CHECK(plan && plan->detail(keep::Rewind::Files) == "Keep the conversation, put the files back");
        CHECK(plan && plan->detail(keep::Rewind::Conversation) == "Keep the files as they are now");
        CHECK(plan && plan->files[0].path == "index.html" && plan->files[0].added == 1 && plan->files[0].removed == 0);
        CHECK(plan && plan->files[2].path == "notes.md" && plan->files[2].created);
        CHECK(!keep::rewind_plan(session, box.home, 3));
        // The CLI's list: one line per request, oldest first, with the files each changed.
        const auto choices = keep::rewind_choices(session, box.home);
        CHECK(choices.size() == 3 && choices[0].first == "Build the site" && choices[0].second == "2 files" && choices[1].second == "1 file");
        CHECK(keep::short_request("Make the atmosphere slider bigger and add a reset button on biosphere") == "Make the atmosphere slider bigger and…");
        CHECK(keep::rewind_from("f") == keep::Rewind::Files && keep::rewind_from("conversation") == keep::Rewind::Conversation && keep::rewind_from("") == keep::Rewind::Both && !keep::rewind_from("maybe"));
    }
    {
        // Files only: the files go back to before the second request; the conversation stays whole.
        Sandbox box;
        SessionStore store(box.home);
        Session session = three_turns(store, box);
        session.ask = OpenAsk{"question", "Which colour?", {"Red", "Blue"}};
        const keep::Outcome done = keep::rewind(session, box.home, 1, keep::Rewind::Files);
        CHECK(session.ask.has_value());
        CHECK(done.ok() && done.message == "Put back 3 files.");
        CHECK(box.read("index.html") == "<h1>Hi</h1>\n" && box.read("style.css") == "a{}\n" && !fs::exists(box.project / "notes.md"));
        CHECK(session.turns.size() == 3 && session.messages.size() == 7 && session.activities.size() == 3);
        CHECK(session.turns[1].undone && session.turns[2].undone && !session.turns[0].undone);
        CHECK(session.pending_note.find("put the files back") != std::string::npos);
    }
    {
        // Conversation only: the second and third requests leave the session; the files stay as they are now.
        Sandbox box;
        SessionStore store(box.home);
        Session session = three_turns(store, box);
        session.ask = OpenAsk{"question", "Which colour?", {"Red", "Blue"}};
        const keep::Outcome done = keep::rewind(session, box.home, 1, keep::Rewind::Conversation);
        // The question leaves with the request it was asked in.
        CHECK(!session.ask);
        CHECK(done.message == "Rewound the conversation to before “Make the slider bigger”. The files are as they were.");
        CHECK(box.read("index.html") == "<h1>Hi</h1>\n<input>\n" && box.read("style.css") == "a{color:green}\n" && fs::exists(box.project / "notes.md"));
        CHECK(session.turns.size() == 1 && session.turns[0].request == "Build the site");
        CHECK(session.messages.size() == 3 && session.messages.back().content == "Built it.");
        CHECK(session.activities.size() == 1);
        CHECK(session.pending_note.find("kept the files") != std::string::npos);
    }
    {
        // Both, with style.css changed by hand since: it is left alone and named; the rest go back and the requests leave.
        Sandbox box;
        SessionStore store(box.home);
        Session session = three_turns(store, box);
        box.write("style.css", "a{color:red}\n");
        const keep::Outcome done = keep::rewind(session, box.home, 1, keep::Rewind::Both);
        CHECK(!done.ok() && done.conflicts == std::vector<std::string>{"style.css"});
        CHECK(std::find(done.done.begin(), done.done.end(), "style.css") == done.done.end() && done.done.size() == 2);
        CHECK(done.message.rfind("Rewound to before “Make the slider bigger” and put back 2 files.", 0) == 0 && done.message.find("style.css changed after Mason edited it") != std::string::npos);
        CHECK(box.read("style.css") == "a{color:red}\n" && box.read("index.html") == "<h1>Hi</h1>\n" && !fs::exists(box.project / "notes.md"));
        CHECK(session.turns.size() == 1 && session.messages.size() == 3 && session.activities.size() == 1);
        // Saved and read again, the session holds only the first request.
        store.save(session);
        const std::optional<Session> reread = store.reload(session.id);
        CHECK(reread && reread->turns.size() == 1 && reread->messages.size() == 3);
    }
    {
        // Rewinding to the first request leaves only the instructions.
        Sandbox box;
        SessionStore store(box.home);
        Session session = three_turns(store, box);
        keep::rewind(session, box.home, 0, keep::Rewind::Both);
        CHECK(session.turns.empty() && session.messages.size() == 1 && session.messages[0].role == "system" && session.activities.empty());
        CHECK(!fs::exists(box.project / "index.html") && !fs::exists(box.project / "style.css"));
    }
}

/// Changes: This run · Whole session · Not committed, their captions and footers, the header's "these" buttons, and a
/// saved Moments panel opening on Changes.
static void test_changes_filter() {
    Sandbox box;
    SessionStore store(box.home);
    Session session = three_turns(store, box);
    CHECK(keep::default_filter(session) == keep::Filter::ThisRun);
    CHECK(keep::filter_key(keep::Filter::NotCommitted) == "git" && keep::filter_label(keep::Filter::WholeSession) == "Whole session" && keep::filter_from("run") == keep::Filter::ThisRun);
    const std::vector<keep::File> run = keep::filtered(session, box.home, keep::Filter::ThisRun);
    CHECK(run.size() == 2 && run[0].path == "style.css" && run[1].path == "notes.md");
    const std::vector<keep::File> all = keep::filtered(session, box.home, keep::Filter::WholeSession);
    CHECK(all.size() == 3);
    CHECK(keep::filter_caption(session, keep::Filter::ThisRun, run.size()) == "From “Make the button green” · 2 files");
    CHECK(keep::filter_caption(session, keep::Filter::WholeSession, all.size()) == "Every change in this session · 3 files");
    CHECK(keep::filter_footer(session, box.home, keep::Filter::ThisRun, run) == "2 to go. The 1 file from earlier runs — see it under Whole session.");
    // Keep these keeps only the files named; the footer then says the earlier one was kept.
    CHECK(keep::keep_these(session, box.home, {"index.html"}).message == "Kept 1 file.");
    CHECK(keep::filter_footer(session, box.home, keep::Filter::ThisRun, keep::filtered(session, box.home, keep::Filter::ThisRun)) ==
          "2 to go. The 1 file from earlier runs was kept earlier — see it under Whole session.");
    // Undo these puts back only this run's files.
    const keep::Outcome undone = keep::undo_these(session, box.home, {"style.css", "notes.md"});
    CHECK(undone.ok() && undone.message == "Put back 2 files." && !fs::exists(box.project / "notes.md"));
    CHECK(box.read("index.html") == "<h1>Hi</h1>\n<input>\n");
    // Not a Git repository: nothing to offer under Not committed.
    CHECK(!keep::in_git(session) && keep::uncommitted(session, box.home).empty());
    // A latest request that changed nothing: the panel opens on the whole session.
    Turn question;
    question.request = "What does this do?";
    session.turns.push_back(question);
    CHECK(keep::default_filter(session) == keep::Filter::WholeSession && keep::filtered(session, box.home, keep::Filter::ThisRun).empty());
    CHECK(keep::filter_caption(session, keep::Filter::ThisRun, 0) == "The latest request changed no files");
    // What the user then changes in the Design tab is listed with that request.
    design::record(session, "design/home.html", "<h1>Hi</h1>\n", "<h1>Hello</h1>\n", false, "Changed text in design/home.html");
    const std::vector<keep::File> mine = keep::filtered(session, box.home, keep::Filter::ThisRun);
    CHECK(keep::default_filter(session) == keep::Filter::ThisRun && mine.size() == 1 && mine[0].path == "design/home.html");
    CHECK(keep::filter_caption(session, keep::Filter::ThisRun, mine.size()) == "From “What does this do?” · 1 file");
    session.turns.erase(session.turns.begin(), session.turns.end() - 1);
    Turn last;
    last.changes = {FileChange{"index.html", std::nullopt, "<h1>Hi</h1>\n"}};
    session.turns.push_back(last);
    CHECK(keep::filter_footer(session, box.home, keep::Filter::ThisRun, keep::filtered(session, box.home, keep::Filter::ThisRun)).find("The 1 file from the first run") != std::string::npos);

    // Not committed: Git's working tree against the last commit, with files Mason did not change marked as outside.
    Sandbox repo;
    repo.write("index.html", "<h1>Hi</h1>\n");
    shell::run("git init -q . && git add . && git -c user.name=t -c user.email=t@t.invalid commit -qm start", Workspace(repo.project.string()), false, 30);
    SessionStore repo_store(repo.home);
    Session tracked = repo_store.create(repo.project.string(), Permission::WorkspaceEdits);
    repo.write("index.html", "<h1>Hi</h1>\n<input>\n");
    repo.write("todo.txt", "by hand\n");
    Turn edit;
    edit.request = "Add an input";
    edit.changes = {FileChange{"index.html", std::string("<h1>Hi</h1>\n"), "<h1>Hi</h1>\n<input>\n"}};
    tracked.turns = {edit};
    CHECK(keep::in_git(tracked));
    const std::vector<keep::File> git = keep::uncommitted(tracked, repo.home);
    const auto named = [&](const std::string& path) { return std::find_if(git.begin(), git.end(), [&](const keep::File& file) { return file.path == path; }); };
    CHECK(git.size() >= 2 && named("index.html") != git.end() && named("todo.txt") != git.end());
    CHECK(named("index.html") != git.end() && !named("index.html")->outside && named("index.html")->before == std::optional<std::string>("<h1>Hi</h1>\n") && named("index.html")->added == 1);
    CHECK(named("todo.txt") != git.end() && named("todo.txt")->outside && named("todo.txt")->created);
    CHECK(keep::filter_caption(tracked, keep::Filter::NotCommitted, git.size()).rfind("Git's working tree against the last commit · ", 0) == 0);
    CHECK(keep::filter_footer(tracked, repo.home, keep::Filter::NotCommitted, git).find("came from outside this session") != std::string::npos);

    // A panel saved as Moments (now gone) opens on Changes; Preview is the Website panel.
    CHECK(keep::panel_from_saved("moments") == "changes" && keep::panel_from_saved("moment") == "changes" && keep::panel_from_saved("activity") == "changes");
    CHECK(keep::panel_from_saved("preview") == "website" && keep::panel_from_saved("files") == "files" && keep::panel_from_saved("plan") == "plan" && keep::panel_from_saved("") == "changes");
}

/// Rich replies (docs/design/rich-replies.md): chart blocks, mermaid diagrams, bad blocks, code headers, tables and
/// what the command line prints for them.
static void test_rich_replies() {
    using namespace mason::visuals;
    // A good chart block.
    std::string problem;
    const std::optional<Chart> chart = parse_chart(R"({"kind":"bar","title":"Revenue by month","x":["Jan","Feb","Mar"],"series":[{"name":"Revenue","values":[4200,5100,6000]}],"unit":"$"})", problem);
    CHECK(chart && problem.empty() && chart->kind == "bar" && chart->title == "Revenue by month" && chart->x.size() == 3 && chart->series.size() == 1 && chart->series[0].values[2] == 6000);
    if (chart) {
        const Drawing drawn = draw_chart(*chart, 640, 320);
        CHECK(!drawn.shapes.empty());
        const size_t bars = std::count_if(drawn.shapes.begin(), drawn.shapes.end(), [](const Shape& shape) { return shape.type == Shape::Type::Rect && shape.ink == Ink::Series; });
        CHECK(bars == 3);
        const std::string picture = svg(drawn);
        CHECK(picture.rfind("<svg", 0) == 0 && picture.find("Revenue by month") != std::string::npos && picture.find("</svg>") != std::string::npos);
    }
    // Other kinds and spellings.
    CHECK(parse_chart(R"({"kind":"line","x":["a","b"],"series":[{"name":"s","values":[1,2]}]})", problem) && problem.empty());
    CHECK(parse_chart(R"({"kind":"pie","x":["a","b"],"series":[{"name":"s","values":[1,2]}]})", problem)->kind == "donut");
    // Bad blocks say why.
    CHECK(!parse_chart("{not json", problem) && problem == "it isn't valid JSON");
    CHECK(!parse_chart(R"({"kind":"radar","x":["a"],"series":[{"values":[1]}]})", problem) && problem.find("isn't a kind Mason draws") != std::string::npos);
    CHECK(!parse_chart(R"({"kind":"bar","x":["a","b"],"series":[{"name":"s","values":[1]}]})", problem) && problem == "“s” has 1 values for 2 labels");
    CHECK(!parse_chart(R"({"kind":"bar","x":["a"],"series":[{"name":"s","values":["x"]}]})", problem) && problem == "a value in “s” isn't a number");
    CHECK(!parse_chart(R"({"kind":"donut","x":["a","b"],"series":[{"name":"s","values":[1,-2]}]})", problem) && problem == "a donut can't show negative values");

    // Mermaid: a flowchart with labels and shapes, a sequence diagram, and a kind not drawn yet.
    const Diagram flow = parse_mermaid("flowchart LR\n  A[Cart] --> B{Paid?}\n  B -- yes --> C(Ship)\n  B -. no .-> A\n");
    CHECK(flow.kind == "flowchart" && flow.direction == "LR" && flow.nodes.size() == 3 && flow.edges.size() == 3);
    CHECK(flow.nodes.size() == 3 && flow.nodes[0].label == "Cart" && flow.nodes[1].shape == "diamond" && flow.nodes[2].shape == "round");
    CHECK(flow.edges.size() == 3 && flow.edges[1].label == "yes" && flow.edges[2].dashed);
    CHECK(!draw_diagram(flow).shapes.empty());
    const Diagram down = parse_mermaid("graph TD\nA-->B\n");
    CHECK(down.kind == "flowchart" && down.direction == "TD" && down.nodes.size() == 2);
    const Diagram talk = parse_mermaid("sequenceDiagram\n  participant Browser\n  Browser->>Server: GET /cart\n  Server-->>Browser: 200 OK\n");
    CHECK(talk.kind == "sequence" && talk.nodes.size() == 2 && talk.messages.size() == 2 && talk.messages[1].dashed && talk.messages[0].text == "GET /cart");
    CHECK(!draw_diagram(talk).shapes.empty());
    const Diagram pie = parse_mermaid("pie title Pets\n  \"Dogs\" : 3\n");
    CHECK(pie.kind.empty() && pie.problem == kNotDrawn && std::string(kNotDrawn) == "This kind of diagram isn't drawn yet");

    // Code headers: a path with lines on the fence, a path on the line before, or the language.
    CodeInfo info = code_info("```js path=src/checkout.js:18-22", "");
    CHECK(info.path == "src/checkout.js" && info.first == 18 && info.last == 22 && info.language == "js" && info.label() == "src/checkout.js · lines 18–22");
    info = code_info("```python", "In `src/app.py`:");
    CHECK(info.path == "src/app.py" && info.label() == "src/app.py");
    info = code_info("```ts src/cart.ts#L3", "");
    CHECK(info.path == "src/cart.ts" && info.first == 3 && info.label() == "src/cart.ts · line 3");
    CHECK(code_info("```rust", "Here is the fix.").label() == "rust" && code_info("```", "").label() == "Code");
    CHECK(fence_language("```chart\n{}\n```") == "chart" && fence_body("```js\nlet a = 1;\n```") == "let a = 1;");
    // Colours: a keyword, a number and a string are pieces of their own.
    const auto rows = highlight("const total = 42; // sum\nlet name = \"cart\";", "js");
    CHECK(rows.size() == 2 && !rows[0].empty() && rows[0][0].kind == Token::Keyword && rows[0][0].text == "const");
    CHECK(std::any_of(rows[0].begin(), rows[0].end(), [](const Piece& piece) { return piece.kind == Token::Number && piece.text == "42"; }));
    CHECK(std::any_of(rows[0].begin(), rows[0].end(), [](const Piece& piece) { return piece.kind == Token::Comment; }));
    CHECK(std::any_of(rows[1].begin(), rows[1].end(), [](const Piece& piece) { return piece.kind == Token::String && piece.text == "\"cart\""; }));

    // Tables: Markdown and CSV copies, aligned columns with numbers to the right, and box rules only for a terminal.
    const std::vector<TableData> found = tables::find("| Month | Revenue |\n|---|---|\n| Jan | 4,200 |\n| February | 51 |\n");
    CHECK(found.size() == 1);
    if (!found.empty()) {
        const TableData& table = found.front();
        CHECK(numeric_column(table, 1) && !numeric_column(table, 0));
        CHECK(table_csv(table) == "Month,Revenue\nJan,\"4,200\"\nFebruary,51\n");
        const std::vector<std::string> plain = table_lines(table, false);
        CHECK(plain.size() == 3 && plain[0] == "Month     Revenue" && plain[1] == "Jan         4,200" && plain[2] == "February       51");
        const std::vector<std::string> boxed = table_lines(table, true);
        CHECK(boxed.size() == 6 && boxed[0].rfind("┌", 0) == 0 && boxed[1] == "│ Month    │ Revenue │" && boxed[5].rfind("└", 0) == 0);
        const std::optional<Chart> from_table = chart_from_table(table);
        CHECK(from_table && from_table->x.size() == 2 && from_table->series.size() == 1);
        const TableData by_revenue = sorted(table, 1, true);
        CHECK(by_revenue.rows[0][0] == "Jan");
    }
    // Inline Markdown in a line or a cell: bold, italic, code and links; markers that open nothing stay as written.
    {
        const std::vector<Span> spans = inline_spans("**Temporary structures** hold *some* `x` and [docs](https://example.com/a)");
        CHECK(spans.size() == 7 && spans[0].bold && spans[0].text == "Temporary structures" && spans[2].italic && spans[2].text == "some" && spans[4].code && spans[4].text == "x");
        CHECK(spans[6].link == "https://example.com/a" && spans[6].text == "docs");
        CHECK(plain_inline("**Temporary structures**") == "Temporary structures" && plain_inline("2 * 3 * 4") == "2 * 3 * 4" && plain_inline("snake_case_name") == "snake_case_name");
        CHECK(plain_inline("_lean_ and __bold__ and \\*stars\\*") == "lean and bold and *stars*" && plain_inline("a ** b") == "a ** b");
    }
    // A table whose cells carry Markdown: CSV drops the markers, numbers in bold still count as numbers, and in a
    // terminal the cells show their words (bold when styled) and long text wraps to the width instead of running over.
    {
        const std::vector<TableData> found = tables::find(
            "| **Approach** | **Why** | Cost |\n|---|---|---|\n| **Temporary structures** | Scaffolding that holds the walls while the concrete sets, then comes down once the structure carries itself | **1,200** |\n"
            "| *Permanent* | Stays | 300 |\n");
        CHECK(found.size() == 1);
        if (!found.empty()) {
            const TableData& table = found.front();
            CHECK(numeric_column(table, 2) && !numeric_column(table, 1));
            CHECK(table_csv(table).rfind("Approach,Why,Cost\nTemporary structures,\"Scaffolding that holds", 0) == 0 && table_csv(table).find("**") == std::string::npos);
            CHECK(table_markdown(table).find("**Temporary structures**") != std::string::npos);
            const std::vector<std::string> wide = table_lines(table, false);
            CHECK(wide.size() == 3 && wide[0].rfind("Approach", 0) == 0 && wide[1].find("**") == std::string::npos);
            const std::vector<std::string> narrow = table_lines(table, true, 60);
            bool fits = true, numbers_whole = false;
            for (const std::string& line : narrow) {
                fits = fits && utf8_length(line) <= 60;
                numbers_whole = numbers_whole || line.find("1,200 │") != std::string::npos;
            }
            CHECK(fits && numbers_whole && narrow.size() > 6 && narrow[1].find("**") == std::string::npos);
            const std::vector<std::string> bold = table_lines(table, true, 60, true);
            CHECK(bold[1].find("\x1b[1mApproach") != std::string::npos && bold[3].find("\x1b[1mTemporary") != std::string::npos);
            const std::vector<std::string> wrapped_terminal = term::rich("| **Approach** | **Why** | Cost |\n|---|---|---|\n| **Temporary structures** | Scaffolding that holds the walls while the concrete sets, then comes down once the structure carries itself | **1,200** |\n",
                                                                         "", true, 50);
            bool all_fit = true;
            for (const std::string& line : wrapped_terminal) all_fit = all_fit && utf8_length(term::bare(line)) <= 50;
            CHECK(all_fit && wrapped_terminal.size() > 6);
        }
    }
    // Pictures and files named in a reply.
    CHECK(pictures("See ![the chart](out/rev.png) here.").size() == 1 && pictures("![a](b.png)")[0].source == "b.png");
    CHECK(without_pictures("See ![the chart](out/rev.png) here.") == "See  here.");
    CHECK(file_badge("reports/revenue.html") == "html" && file_badge("notes.txt").empty());
    // The result card's changed files: pages open in Preview, the rest in the file viewer; past 3, one line for the rest.
    CHECK(opens_in_preview("site/index.html") && opens_in_preview("About.HTM") && !opens_in_preview("style.css") && !opens_in_preview("report.pdf"));
    CHECK(more_in_changes(3).empty() && more_in_changes(4) == "1 more file" && more_in_changes(15) == "12 more files");
    const std::vector<Visual> shown = mason::visuals::visuals("Here:\n\n```chart\n{\"kind\":\"bar\",\"title\":\"Sales\",\"x\":[\"a\"],\"series\":[{\"name\":\"s\",\"values\":[1]}]}\n```\n\n| a | b |\n|---|---|\n| x | 1 |\n\nOpen `reports/revenue.html`.\n");
    CHECK(shown.size() == 3 && shown[0].kind == "chart" && shown[0].title == "Sales" && shown[1].kind == "table" && shown[2].kind == "page" && shown[2].source == "reports/revenue.html");

    // The command line: one line per chart or diagram, saved as SVG under .mason/out; one that can't be drawn is its source.
    Sandbox box;
    CHECK(slug("Revenue by month") == "revenue-by-month");
    CHECK(saved_line("Chart", "Revenue by month", ".mason/out/revenue-by-month.svg") == "▸ Chart “Revenue by month” saved to .mason/out/revenue-by-month.svg");
    if (chart) {
        const std::string where = save_svg(draw_chart(*chart, 640, 320), chart->title, box.project, box.project / ".mason" / "out", problem);
        CHECK(where == ".mason/out/revenue-by-month.svg" && fs::exists(box.project / ".mason" / "out" / "revenue-by-month.svg"));
    }
    const std::string reply = "Revenue grew.\n\n```chart\n{\"kind\":\"bar\",\"title\":\"Revenue by month\",\"x\":[\"Jan\",\"Feb\"],\"series\":[{\"name\":\"Revenue\",\"values\":[1,2]}]}\n```\n\n"
                              "```mermaid\nflowchart LR\nA-->B\n```\n\n```chart\n{oops\n```\n\n| Month | Revenue |\n|---|---|\n| Jan | 4,200 |\n\nIn `src/app.py`:\n\n```python\nx = 1\n```\n";
    const std::vector<std::string> printed = term::rich(reply, box.project.string(), false);
    const auto has = [&](const std::string& line) { return std::find(printed.begin(), printed.end(), line) != printed.end(); };
    CHECK(has("Revenue grew."));
    // A chart with the same title but other numbers is saved beside the first, not over it.
    CHECK(has("▸ Chart “Revenue by month” saved to .mason/out/revenue-by-month-2.svg"));
    CHECK(has("▸ Diagram “Diagram” saved to .mason/out/diagram.svg") && fs::exists(box.project / ".mason" / "out" / "diagram.svg"));
    CHECK(has("┌─ Chart") && has("│ {oops") && has("This block could not be drawn."));
    CHECK(has("Month  Revenue") && has("Jan      4,200"));
    CHECK(has("┌─ src/app.py") && has("│ x = 1") && has("└─"));
    const std::vector<std::string> notes = term::saved_notes(reply, box.project.string());
    CHECK(notes.size() == 2 && notes[0].rfind("▸ Chart", 0) == 0 && notes[1].rfind("▸ Diagram", 0) == 0);
    // In colour the table has box rules.
    const std::vector<std::string> styled = term::rich("| a | b |\n|---|---|\n| x | 1 |\n", box.project.string(), true);
    CHECK(!styled.empty() && styled[0].rfind("┌", 0) == 0);
    // The prompts teach the chart block.
    CHECK(std::string(kPromptNote).find("```chart") != std::string::npos);
}

static void test_live_runs() {
    // ---- the stream: reasoning, <think> split across pieces, a tool call's name before its arguments ----
    {
        StreamAssembler assembler;
        std::string text, thought;
        std::vector<std::string> events;
        StreamSink sink;
        sink.text = [&](const std::string& piece) { text += piece; events.push_back("text"); };
        sink.reasoning = [&](const std::string& piece) { thought += piece; };
        sink.tool_call_started = [&](size_t index, const std::string& name) { events.push_back("call " + std::to_string(index) + " " + name); };
        size_t last_lines = 0, last_bytes = 0;
        std::string head;
        sink.tool_args = [&](size_t, size_t bytes, size_t lines, const std::string& first) { last_bytes = bytes; last_lines = lines; head = first; events.push_back("args"); };
        assembler.feed(R"(data: {"choices":[{"delta":{"reasoning_content":"Look at "}}]})", &sink);
        assembler.feed(R"(data: {"choices":[{"delta":{"content":"<thi"}}]})", &sink);
        assembler.feed(R"(data: {"choices":[{"delta":{"content":"nk>the file</th"}}]})", &sink);
        assembler.feed(R"(data: {"choices":[{"delta":{"content":"ink>I'll write it."}}]})", &sink);
        assembler.feed(R"(data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"write_file","arguments":""}}]}}]})", &sink);
        CHECK(!events.empty() && events.back() == "call 0 write_file");  // the row can show before any argument arrives
        assembler.feed(R"(data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"path\":\"big.js\",\"content\":\"a\\nb\\n"}}]}}]})", &sink);
        CHECK(last_lines == 2 && head.find("big.js") != std::string::npos && live::subject_from_arguments(head) == "big.js");
        assembler.feed(R"(data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"c\\n\"}"}}]},"finish_reason":"tool_calls"}]})", &sink);
        CHECK(last_lines == 3 && last_bytes > 30);
        const ModelReply reply = assembler.finish();
        CHECK(reply.text == "I'll write it.");  // the caller hands the returned text on
        CHECK(thought == "Look at the file" && reply.reasoning == "Look at the file");
        CHECK(reply.tool_calls.size() == 1 && reply.tool_calls[0].name == "write_file");
        CHECK(live::tool_label("write_file", "big.js", 412) == "Writing big.js · 412 lines");
    }

    // ---- a real stream, paced: text and the tool row arrive while the server is still writing ----
    {
        std::vector<std::string> lines = {R"({"choices":[{"delta":{"reasoning_content":"Plan."}}]})", R"({"choices":[{"delta":{"content":"Writing "}}]})",
                                          R"({"choices":[{"delta":{"content":"the file.\n"}}]})",
                                          R"({"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"write_file","arguments":"{\"path\":\"a.js\","}}]}}]})"};
        for (int i = 0; i < 6; i++) lines.push_back(R"({"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"x\\n"}}]}}]})");
        lines.push_back(R"({"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"}"}}]},"finish_reason":"tool_calls"}]})");
        lines.push_back("[DONE]");
        PacedSse server(lines, 40);
        OpenAIClient client({server.url(), "m", ""});
        using Clock = std::chrono::steady_clock;
        Clock::time_point first_text{}, first_thought{}, call_started{};
        StreamSink sink;
        sink.text = [&](const std::string&) { if (first_text == Clock::time_point{}) first_text = Clock::now(); };
        sink.reasoning = [&](const std::string&) { if (first_thought == Clock::time_point{}) first_thought = Clock::now(); };
        sink.tool_call_started = [&](size_t, const std::string&) { call_started = Clock::now(); };
        const ModelReply reply = client.stream(std::vector<ChatMessage>(1, ChatMessage{"user", "hi", {}, ""}), {}, sink, nullptr);
        server.thread.join();
        CHECK(reply.tool_calls.size() == 1 && reply.text.find("Writing the file.") != std::string::npos);
        CHECK(server.sent.size() == lines.size());
        if (server.sent.size() == lines.size()) {
            // Within one flush: each piece is handed on long before the next one is even written (40 ms later).
            CHECK(first_thought != Clock::time_point{} && first_thought - server.sent[0] < std::chrono::milliseconds(30));
            CHECK(first_text != Clock::time_point{} && first_text - server.sent[1] < std::chrono::milliseconds(30));
            // The row shows before the call's arguments are finished.
            CHECK(call_started != Clock::time_point{} && call_started < server.sent[lines.size() - 2]);
        }
    }

    // ---- the live turn: Getting ready, thinking, the text before a tool call stays, rows claimed by their activity ----
    {
        live::Turn turn;
        turn.start();
        CHECK(turn.items.size() == 1 && turn.items[0].kind == live::ItemKind::Preparing && turn.phrase() == "Getting ready");
        turn.apply({AgentEvent::Kind::ModelCallStarted, "step", {}});
        CHECK(turn.items[0].state == "completed");
        CHECK(turn.apply({AgentEvent::Kind::Reasoning, "Hmm", {}}));
        CHECK(turn.apply({AgentEvent::Kind::Text, "I'll read it.", {}}));
        CHECK(turn.items[1].kind == live::ItemKind::Thinking && turn.items[1].closed);
        AgentEvent started{AgentEvent::Kind::ToolCallStarted, "read_file", {}};
        CHECK(turn.apply(started));
        Activity reading;
        reading.id = "a1";
        reading.tool = "read_file";
        reading.subject = "calc.py";
        reading.state = "running";
        CHECK(!turn.apply({AgentEvent::Kind::ActivityStarted, "", reading}));  // claims the row the call started
        reading.state = "completed";
        turn.apply({AgentEvent::Kind::ActivityFinished, "", reading});
        turn.apply({AgentEvent::Kind::ModelCallStarted, "step", {}});
        turn.apply({AgentEvent::Kind::Text, "Done.", {}});
        turn.finish();
        CHECK(turn.items.size() == 5);
        CHECK(turn.items[2].kind == live::ItemKind::Text && turn.items[2].text == "I'll read it.");  // the preamble is kept
        CHECK(turn.items[3].kind == live::ItemKind::Tool && turn.items[3].activity && turn.items[3].state == "completed" && turn.items[3].subject == "calc.py");
        CHECK(turn.items[4].text == "Done." && turn.items[4].closed);
    }

    // ---- the engine keeps what was thought and said before the tool calls with the turn ----
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root());
        ScriptedModel model;
        ModelReply first = call("read_file", {{"path", "calc.py"}});
        first.text = "I'll read calc.py first.";
        model.replies = {first, say("It subtracts.")};
        live::Turn shown;
        shown.start();
        std::vector<AgentEvent::Kind> kinds;
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [&](const AgentEvent& event) { kinds.push_back(event.kind); shown.apply(event); });
        agent.run(session, "Why does add fail?");
        CHECK(session.turns.back().answer == "It subtracts.");
        const std::vector<TurnNote>& notes = session.turns.back().notes;
        CHECK(std::any_of(notes.begin(), notes.end(), [](const TurnNote& note) { return note.kind == "text" && note.text == "I'll read calc.py first."; }));
        CHECK(std::count(kinds.begin(), kinds.end(), AgentEvent::Kind::ModelCallStarted) >= 2);
        // Drawn again from the saved turn, the preamble comes before the read.
        const live::Turn replayed = live::replay(session.turns.back(), session.activities);
        size_t text_at = 99, tool_at = 99;
        for (size_t i = 0; i < replayed.items.size(); i++) {
            if (replayed.items[i].kind == live::ItemKind::Text && replayed.items[i].text == "I'll read calc.py first.") text_at = i;
            if (replayed.items[i].kind == live::ItemKind::Tool && replayed.items[i].tool == "read_file") tool_at = i;
        }
        CHECK(text_at < tool_at && tool_at != 99);
        // The saved session keeps the notes.
        SessionStore reloaded(box.home);
        CHECK(!reloaded.sessions().empty() && reloaded.sessions()[0].turns.back().notes.size() == notes.size());
    }

    // ---- Markdown that grows: closed blocks stay, only the tail is open ----
    {
        const std::vector<live::Block> growing = live::blocks("# Title\n\nFirst para.\n\nSecond", false);
        CHECK(growing.size() == 3 && growing[0].closed && growing[1].closed && !growing[2].closed && growing[2].kind == "prose");
        const std::vector<live::Block> fence = live::blocks("```js\nlet a;\n", false);
        CHECK(fence.size() == 1 && fence[0].kind == "code" && !fence[0].closed);
        const std::vector<live::Block> done = live::blocks("| a |\n|---|\n| 1 |", true);
        CHECK(done.size() == 1 && done[0].kind == "table" && done[0].closed);
    }

    // ---- the terminal: whole lines go out as they arrive; an open fence or table waits ----
    {
        live::LineStream stream;
        CHECK(stream.feed("Hel").empty() && stream.holding());
        CHECK(stream.feed("lo\nwor") == "Hello\n");
        CHECK(stream.feed("ld\n```js\nlet a;\n") == "world\n");  // the fence waits
        CHECK(stream.feed("```\n") == "```js\nlet a;\n```\n");
        CHECK(stream.feed("| a |\n|---|\n").empty());
        CHECK(stream.feed("| 1 |\nAfter\nTai") == "| a |\n|---|\n| 1 |\nAfter\n");
        CHECK(stream.finish() == "Tai" && !stream.holding());
    }

    // ---- the activity line names the phase only; the row carries the label, the counts and its own time ----
    {
        live::Turn turn;
        turn.start();
        const auto now = live::Clock::now();
        turn.apply({AgentEvent::Kind::ModelCallStarted, "step", {}});
        AgentEvent writing{AgentEvent::Kind::ToolCallStarted, "write_file", {}};
        turn.apply(writing);
        AgentEvent args{AgentEvent::Kind::ToolArgs, R"({"path":"big.js","content":"a\nb)", {}};
        args.lines = 356;
        turn.apply(args);
        CHECK(turn.phrase(now) == "Working");
        CHECK(live::tool_label(turn.items.back().tool, turn.items.back().subject, turn.items.back().lines) == "Writing big.js · 356 lines");
        turn.apply({AgentEvent::Kind::ModelCallStarted, "step", {}});
        turn.apply({AgentEvent::Kind::Text, "Done", {}});
        CHECK(turn.phrase(now) == "Writing");
        AgentEvent check{AgentEvent::Kind::Check, "Checking the result", {}};
        check.id = "c1";
        check.state = "running";
        turn.apply(check);
        CHECK(turn.phrase(now) == "Checking");
    }

    // ---- lists in the terminal: nested bullets, numbers and + items, with their inline code and bold ----
    {
        const std::vector<std::string> shown = term::markdown("- one `x`\n  - two **b**\n    + three\n1. first\n   2) second\nplain");
        CHECK(shown.size() == 6);
        if (shown.size() == 6) {
            CHECK(shown[0] == "\u2022 one `x`" || shown[0].find("one") != std::string::npos);
            CHECK(shown[1].rfind("  \u25e6 two", 0) == 0 || shown[1].find("\u25e6") != std::string::npos);
            CHECK(shown[2].find("\u25aa") != std::string::npos && shown[2].find("three") != std::string::npos);
            CHECK(shown[3].find("1.") != std::string::npos && shown[3].find("first") != std::string::npos);
            CHECK(shown[4].rfind("   ", 0) == 0 && shown[4].find("2.") != std::string::npos && shown[4].find("second") != std::string::npos);
            CHECK(shown[5] == "plain");
        }
    }
}

// Stepping out of the Auto sandbox for one command (step_out), the network default that asks, the model's thinking
// kept with each reply, and the no-model words; the same checks as Windows (StepOutChecks).
static void test_step_out() {
    const auto quiet = [](const AgentEvent&) {};
    Sandbox box;
    SessionStore store(box.home);
    const Workspace workspace(box.project.string());
    box.write("README.md", "# Avixar\n");
    const auto rejects = [](const std::string& arguments) {
        try {
            step_out::wanted(json::parse(arguments), Permission::Auto);
            return false;
        } catch (const Error&) {
            return true;
        }
    };

    // The two fields: together, with a short reason; outside Auto they change nothing.
    CHECK(step_out::wanted(json::parse(R"({"outside_sandbox": true, "reason": "npm install needs the registry."})"), Permission::Auto));
    CHECK(!step_out::wanted(json::parse(R"({"outside_sandbox": true, "reason": "npm install needs the registry."})"), Permission::ReviewEdits));
    CHECK(!step_out::wanted(json::parse(R"({"outside_sandbox": false, "reason": ""})"), Permission::Auto));
    CHECK(!step_out::asked(json::parse(R"({"command": "ls"})")) && step_out::asked(json::parse(R"({"reason": "why"})")));
    CHECK(rejects(R"({"outside_sandbox": true, "reason": " "})") && rejects(R"({"outside_sandbox": true})") && rejects(R"({"reason": "why"})") &&
          rejects(R"({"outside_sandbox": "yes", "reason": "why"})") && !rejects(json{{"outside_sandbox", true}, {"reason", std::string(301, 'x')}}.dump()));  // no length refusal (agent-loop.md §6)
    // A sandboxed failure keeps its JSON and adds the way out; plain output gets it on its own line.
    const json hinted = json::parse(step_out::with_hint(json{{"ExitCode", 1}, {"Output", "npm ERR! network"}}.dump()));
    CHECK(hinted["ExitCode"] == 1 && hinted["sandbox"].get<std::string>().find("outside_sandbox true") != std::string::npos);
    CHECK(step_out::with_hint("exit 1\nnpm ERR!").rfind("exit 1\nnpm ERR!\nThis ran inside the Auto sandbox", 0) == 0);
    CHECK(step_out::detail(" Needs the registry. ", "/work").rfind("Why: Needs the registry.\n\nWorking directory: /work\n\nThis one command runs outside the Auto sandbox, with your Linux account", 0) == 0);

    // The tools offer the fields without requiring them.
    {
        Session session = store.create(workspace.root(), Permission::Auto);
        std::vector<ToolSpec> offered = Agent::tools();
        const std::vector<ToolSpec> extra = Agent::extra_tools(session, workspace, false, box.home);
        offered.insert(offered.end(), extra.begin(), extra.end());
        int seen = 0;
        for (const ToolSpec& tool : offered) {
            if (tool.name != "run_command") continue;
            seen++;
            const json& required = tool.parameters["required"];
            CHECK(tool.parameters["properties"].contains("outside_sandbox") && !tool.parameters["properties"]["reason"].contains("maxLength"));
            CHECK(std::find(required.begin(), required.end(), "outside_sandbox") == required.end() && std::find(required.begin(), required.end(), "reason") == required.end());
            CHECK(tool.description.find("outside_sandbox") != std::string::npos);
        }
        CHECK(seen == 1);  // one command tool (docs/design/harness-like-codex-claude.md §3)
    }

    // In Auto the user is asked first; allowed, the one command runs outside the sandbox and says so. The instructions
    // say to step out instead of giving up, and that a framework is a package, not a workload.
    {
        Session automatic = store.create(workspace.root(), Permission::Auto);
        automatic.network = "off";
        std::vector<ApprovalRequest> asked;
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "echo stepped-out"}, {"outside_sandbox", true}, {"reason", "The restore needs registry.npmjs.org."}}),
                         call("run_command", {{"program", "sh"}, {"arguments", json::array({"-c", "echo command-out"})}, {"directory", "."}, {"outside_sandbox", true}, {"reason", "The compiler is refused."}}), say("Done.")};
        Agent agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request); return true; }, quiet);
        agent.run(automatic, "Restore the packages.");
        CHECK(asked.size() == 2);
        if (asked.size() == 2) {
            CHECK(asked[0].heading == step_out::kTitle && asked[0].title == "echo stepped-out" && starts_with(asked[0].detail, "bash · in ") && asked[0].detail.find("\n\nWhy: The restore needs registry.npmjs.org.") != std::string::npos && asked[0].subject == "echo stepped-out");
            CHECK(asked[1].heading == step_out::kTitle && asked[1].title == "sh -c 'echo command-out'" && starts_with(asked[1].detail, "in ") && asked[1].detail.find("\n\nWhy: The compiler is refused.") != std::string::npos);
        }
        CHECK(automatic.activities.size() >= 2);
        if (automatic.activities.size() >= 2) {
            CHECK(automatic.activities[0].state == "completed" && automatic.activities[0].result.find("stepped-out") != std::string::npos && starts_with(automatic.activities[0].subject, "Outside the sandbox · "));
            CHECK(automatic.activities[1].state == "completed" && automatic.activities[1].result.find("command-out") != std::string::npos && starts_with(automatic.activities[1].subject, "Outside the sandbox · "));
        }
        CHECK(!model.seen.empty() && model.seen[0][0].content.find("outside_sandbox") != std::string::npos && model.seen[0][0].content.find("Microsoft.WindowsAppSDK") == std::string::npos &&
              model.seen[0][0].content.find("never offer that as the way forward") != std::string::npos);
    }

    // Declined, nothing runs; a saved rule for the command answers the way it does for a reviewed command.
    {
        Session declined = store.create(workspace.root(), Permission::Auto);
        declined.network = "off";
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "touch should-not-run"}, {"outside_sandbox", true}, {"reason", "Needs the internet."}}), say("Stopped.")};
        Agent agent(store, model, [](const ApprovalRequest&) { return false; }, quiet);
        agent.run(declined, "Restore the packages.");
        CHECK(!declined.activities.empty() && declined.activities[0].state == "denied" && !fs::exists(box.project / "should-not-run"));

        ApprovalRules(box.home, declined.workspace).add("run_shell", "echo ruled");
        Session ruled = store.create(workspace.root(), Permission::Auto);
        ruled.network = "off";
        int questions = 0;
        ScriptedModel again;
        again.replies = {call("run_shell", {{"command", "echo ruled out"}, {"outside_sandbox", true}, {"reason", "Needs the internet."}}), say("Done.")};
        Agent ruled_agent(store, again, [&](const ApprovalRequest&) { questions++; return false; }, quiet);
        ruled_agent.run(ruled, "Restore the packages.");
        CHECK(questions == 0 && !ruled.activities.empty() && ruled.activities[0].state == "completed" && ruled.activities[0].result.find("ruled out") != std::string::npos);
    }

    // Outside Auto the fields change nothing: the command is reviewed as usual.
    {
        Session reviewed = store.create(workspace.root(), Permission::ReviewEdits);
        std::vector<ApprovalRequest> asked;
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "echo reviewed"}, {"outside_sandbox", true}, {"reason", "Needs the internet."}}), say("Done.")};
        Agent agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request); return true; }, quiet);
        agent.run(reviewed, "Run it.");
        CHECK(asked.size() == 1 && !asked.empty() && asked[0].title == "echo reviewed" && !reviewed.activities.empty() && !starts_with(reviewed.activities[0].subject, "Outside the sandbox"));
    }

    // A sandboxed command that fails (or a sandbox that refuses it) tells the model the way out.
    {
        Session automatic = store.create(workspace.root(), Permission::Auto);
        automatic.network = "off";
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "exit 3"}}), say("Failed.")};
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, quiet);
        agent.run(automatic, "Run it.");
        bool told = false;
        for (const ChatMessage& message : automatic.messages) told = told || (message.role == "tool" && message.content.find("run the same command again with outside_sandbox true") != std::string::npos);
        if (shell::sandbox_available()) {
            CHECK(!told);  // an ordinary failure gets no outside-sandbox note (agent-loop.md §13)
        } else {
            // Where the sandbox cannot start at all (bubblewrap missing, or user namespaces forbidden as on some CI
            // runners), the failure is the sandbox's own, so the model is told the way out.
            CHECK(told && !automatic.activities.empty() && automatic.activities[0].result.find("The sandbox (bubblewrap) is unavailable") != std::string::npos);
        }
    }

    // The internet default: with nothing set, commands ask before each new site.
    CHECK(network_settings::mode(box.home) == "ask" && network_settings::asks(store.create(workspace.root(), Permission::Auto), box.home));

    // The model's thinking stays with its reply, trimmed, and shows open as "Thought" when drawn again.
    {
        Session thinking = store.create(workspace.root(), Permission::ReadOnly);
        thinking.ask_only = true;
        ScriptedModel model;
        ModelReply reply = say("The README names the app.");
        reply.reasoning = "  The user asks what the app is called; README.md says Avixar.  ";
        model.replies = {reply};
        Agent agent(store, model, [](const ApprovalRequest&) { return false; }, quiet);
        agent.run(thinking, "What is the app called?");
        const Turn& turn = thinking.turns.back();
        const auto thought = std::find_if(turn.notes.begin(), turn.notes.end(), [](const TurnNote& note) { return note.kind == "thinking"; });
        CHECK(thought != turn.notes.end() && thought->text == "The user asks what the app is called; README.md says Avixar.");
        const live::Turn shown = live::replay(turn, {});
        CHECK(!shown.items.empty() && shown.items.front().kind == live::ItemKind::Thinking && shown.items.front().replayed);
    }
    const std::string long_thought = std::string(reasoning::kLimit, 'a') + "the end";
    CHECK(ends_with(reasoning::keep(long_thought), "the end") && utf8_length(reasoning::keep(long_thought)) == reasoning::kLimit + 1 && starts_with(reasoning::keep(long_thought), "…") && reasoning::keep("").empty());
    CHECK(std::string(reasoning::kCaption) == "Thought");

    // No model, or one Mason picked: said in words.
    CHECK(model_words::picked("Qwen4", model_words::kPickRunning) == "Using Qwen4 · this session had no model, so Mason picked it because it is the model running now. Change it in the title bar.");
    CHECK(std::string(model_words::kOneModel) == "Mason uses one model. Pick it with /model.");
    CHECK(std::string(model_words::kNoModelTitle) == "Choose a model first" && std::string(model_words::kNoModel) == "This session has no model to run. Add or start one in Models, then send again.");
}

// Files access, option C: the same rules as Windows CodeFileMentions (Typing, Insert, Find, Suggest, Tree, Attach, Marks).
static void test_file_mentions() {
    namespace fm = file_mentions;
    CHECK(std::string(fm::kFilterHint) == "Filter files (Ctrl+P)" && std::string(fm::kButtonTip) == "Browse the project's files (Ctrl+Shift+E)" && fm::kReferenceLimit == 6);

    // Typing: the partial after an @ the caret is in; not inside a word (an email address), not after a space.
    CHECK(fm::typing("see @src/ap", 11) == std::optional<std::string>("src/ap"));
    CHECK(fm::typing("see @src/ap", 7) == std::optional<std::string>("sr"));
    CHECK(fm::typing("@", 1) == std::optional<std::string>(""));
    CHECK(!fm::typing("mail a@b.c", 10));
    CHECK(!fm::typing("@app.js done", 12));
    CHECK(!fm::typing("hi @x", 2));
    CHECK(!fm::typing("", 0) && !fm::typing("plain words", 50));

    // Insert: the partial becomes @path and a space, a path with spaces in quotes; the caret lands after it.
    CHECK(fm::insert("see @ap", 7, "src/app.js") == std::make_pair(std::string("see @src/app.js "), size_t(16)));
    CHECK(fm::insert("see @ap more", 7, "src/app.js") == std::make_pair(std::string("see @src/app.js more"), size_t(16)));
    CHECK(fm::insert("@my", 3, "docs/my file.md") == std::make_pair(std::string("@\"docs/my file.md\" "), size_t(19)));
    CHECK(fm::insert("hi ", 3, "a.js") == std::make_pair(std::string("hi @a.js "), size_t(9)));
    CHECK(fm::insert("@ap.x tail", 3, "app.js") == std::make_pair(std::string("@app.js tail"), size_t(8)));

    // Find: @path and @"path with spaces", case-insensitive when not exact, trailing punctuation dropped, no repeats.
    const std::vector<std::string> files = {"src/app.js", "README.md", "docs/my file.md", "index.html"};
    CHECK(fm::find("look at @src/app.js, then @readme.md and @\"docs/my file.md\". Also mail@index.html and @src/app.js again", files) ==
          std::vector<std::string>({"src/app.js", "README.md", "docs/my file.md"}));
    CHECK(fm::find("@./src\\app.js", files) == std::vector<std::string>({"src/app.js"}));
    CHECK(fm::find("@missing.js @ @\"unclosed", files).empty());
    CHECK(fm::find("(@index.html)", files).empty());
    CHECK(fm::find("open @index.html)", files) == std::vector<std::string>({"index.html"}));

    // Suggest: name starts with it, then name contains it, then path contains it, then the letters in order;
    // shorter paths first within each.
    const std::vector<std::string> project = {"src/app.js", "src/lib/apply.ts", "app.css", "docs/map.md", "test/happy.js", "zebra.txt"};
    CHECK(fm::suggest("app", project) == std::vector<std::string>({"app.css", "src/app.js", "src/lib/apply.ts", "test/happy.js"}));
    CHECK(fm::suggest("APP", project) == fm::suggest("app", project));
    CHECK(fm::suggest("app", project, 2) == std::vector<std::string>({"app.css", "src/app.js"}));
    CHECK(fm::suggest("sapp", project) == std::vector<std::string>({"src/app.js", "test/happy.js", "src/lib/apply.ts"}));
    CHECK(fm::suggest("src\\app", project) == std::vector<std::string>({"src/app.js", "src/lib/apply.ts"}));
    CHECK(fm::suggest("  ", project, 3) == std::vector<std::string>({"app.css", "zebra.txt", "src/app.js"}));
    CHECK(fm::suggest("qqq", project).empty());

    // Tree: folders before files at each level, then by name; folders end in /, changed files carry their mark.
    fm::Marks marks;
    marks["src/app.js"] = "M";
    marks["readme.md"] = "A";
    const std::vector<fm::TreeRow> rows = fm::tree({"src/app.js", "README.md", "src/lib/b.ts", "docs/a.md", "src/a.css"}, marks);
    std::vector<std::string> shown;
    for (const fm::TreeRow& row : rows) shown.push_back(std::to_string(row.depth) + "|" + row.name + "|" + (row.folder ? "F" : "f") + "|" + row.mark);
    CHECK(shown == std::vector<std::string>({"0|docs/|F|", "1|a.md|f|", "0|src/|F|", "1|lib/|F|", "2|b.ts|f|", "1|a.css|f|", "1|app.js|f|M", "0|README.md|f|A"}));
    CHECK(fm::tree({}, marks).empty());

    // Attach: the named files join the references once each, up to six; the request is not changed.
    Session session;
    CHECK(fm::attach(session, "fix @src/app.js and @README.md", files) == std::vector<std::string>({"src/app.js", "README.md"}));
    CHECK(fm::attach(session, "again @src/app.js", files).empty() && session.references.size() == 2);
    session.references = {"1", "2", "3", "4", "5", "6"};
    CHECK(fm::attach(session, "@index.html", files).empty() && session.references.size() == 6);
    session.references = {"src/app.js"};
    Session reread = session_from_json(to_json(session));
    CHECK(reread.references == std::vector<std::string>({"src/app.js"}));
    CHECK(!to_json(Session{}).contains("references"));

    // Marks: A when the latest request that changed a file created it, M otherwise; undone requests and undone files left out.
    Session changed;
    Turn first, second, dropped;
    first.changes = {FileChange{"a.js", std::nullopt, "x"}, FileChange{"b.js", std::string("old"), "new"}};
    second.changes = {FileChange{"a.js", std::string("x"), "y"}, FileChange{"d.js", std::nullopt, "d"}};
    dropped.changes = {FileChange{"c.js", std::nullopt, "c"}};
    dropped.undone = true;
    changed.turns = {first, second, dropped};
    const fm::Marks all = fm::marks(changed);
    CHECK(all.size() == 3 && all.at("a.js") == "M" && all.at("b.js") == "M" && all.at("d.js") == "A" && !all.count("c.js"));
    CHECK(all.count("A.JS") == 1);
    const fm::Marks kept = fm::marks(changed, {"b.js"});
    CHECK(kept.size() == 2 && !kept.count("b.js"));
    // A file the request made stays new when the user changes it in the Design tab.
    changed.turns[1].design = {FileChange{"d.js", std::string("d"), "e"}, FileChange{"b.js", std::string("new"), "newer"}};
    CHECK(fm::marks(changed).at("d.js") == "A" && fm::marks(changed).at("b.js") == "M");
}

/// docs/design/harness-speed.md: the shared edit rules, the tools' new arguments, several calls per response, the
/// staleness guard, the sandbox question's words, the build note, Continue, launch arguments and precision.
static void test_harness_speed() {
    namespace ed = mason::edits;
    // §3 Forgiving matches: exact, then CRLF/LF, then trailing whitespace, then leading indentation.
    {
        const ed::Found exact = ed::find("a\nb\nc\n", "b\n");
        CHECK(exact.matches.size() == 1 && !exact.loose && exact.matches[0].line == 2);
        const ed::Found crlf = ed::find("one\r\ntwo\r\nthree\r\n", "one\ntwo\n");
        CHECK(crlf.matches.size() == 1 && crlf.loose);
        CHECK(ed::apply("one\r\ntwo\r\nthree\r\n", crlf, "uno\ndos\n", false) == "uno\r\ndos\r\nthree\r\n");  // the file keeps its line endings
        const ed::Found trailing = ed::find("int a;   \nint b;\n", "int a;\nint b;");
        CHECK(trailing.matches.size() == 1 && trailing.loose);
        const ed::Found indent = ed::find("def f():\n        return 1\n", "def f():\n    return 1");
        CHECK(indent.matches.size() == 1 && indent.loose && indent.matches[0].line == 1);
        CHECK(ed::find("a\nb\n", "zzz").matches.empty());
        const ed::Found twice = ed::find("x = 1\ny = 2\nx = 1\n", "x = 1");
        CHECK(twice.matches.size() == 2 && twice.matches[1].line == 3);
        CHECK(ed::apply("x = 1\ny = 2\nx = 1\n", twice, "x = 9", true) == "x = 9\ny = 2\nx = 9\n");
        CHECK(ed::several("v.py", twice) == "old_text matches 2 places in v.py (lines 1, 3). Nothing was changed. Include more surrounding lines so it matches once, or set replace_all to true to replace every one.");
        // The closest lines, numbered, at most 20.
        const std::string closest = ed::closest("alpha\nbeta\ngamma = compute(1)\ndelta\n", "gamma = compute(2)");
        CHECK(closest.find("3\tgamma = compute(1)") != std::string::npos);
        // Results show the path, +a −r and the changed region with 3 lines of context, numbered.
        const std::string result = ed::result("Edited", "a.txt", std::string("1\n2\n3\n4\n5\n6\n7\n8\n9\n"), "1\n2\n3\n4\nFIVE\n6\n7\n8\n9\n", true);
        CHECK(starts_with(result, "Edited a.txt (+1 −1), matched ignoring whitespace.\n"));
        CHECK(result.find("2\t2\n") != std::string::npos && result.find("5\tFIVE") != std::string::npos && result.find("8\t8") != std::string::npos && result.find("1\t1\n") == std::string::npos && result.find("9\t9") == std::string::npos);
        CHECK(ed::numbered("a\nb\nc\n", 2, 3) == "2\tb\n3\tc");
        // Globs: a pattern without a slash matches the file name; ** crosses folders; {a,b} picks one.
        CHECK(ed::glob_match("*.py", "src/deep/calc.py") && !ed::glob_match("*.py", "calc.pyc"));
        CHECK(ed::glob_match("src/**/*.ts", "src/a/b/c.ts") && !ed::glob_match("src/**/*.ts", "lib/c.ts"));
        CHECK(ed::glob_match("*.{c,h}", "x.h") && ed::glob_match("test_?.py", "test_1.py"));
    }

    Sandbox box;
    SessionStore store(box.home);
    const std::string root = Workspace(box.project.string()).root();
    const auto never = [](const ApprovalRequest&) { return false; };
    const auto quiet = [](const AgentEvent&) {};
    std::string lines;
    for (int i = 1; i <= 10; i++) lines += "line " + std::to_string(i) + "\n";
    box.write("ten.txt", lines);
    box.write("src/app.js", "const value = compute(1);\nconsole.log(value);\n");
    box.write("src/notes.md", "compute later\n");

    // §3 search_files with a file or folder path and a glob; list_files with a glob.
    {
        const Workspace workspace(box.project.string());
        CHECK(workspace.search("compute", 100, 0, "src/app.js").size() == 1);
        CHECK(workspace.search("compute", 100, 0, "src").size() == 2);
        const auto globbed = workspace.search("compute", 100, 0, ".", "*.js");
        CHECK(globbed.size() == 1 && globbed[0].path == "src/app.js");
        CHECK_THROWS(workspace.search("compute", 100, 0, "missing"));
    }

    // §2 several calls in one response run in order; §3 read_file offset/limit; list_files glob; prompt words.
    {
        Session session = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel model;
        ModelReply three;
        three.tool_calls = {{"c1", "read_file", json{{"path", "ten.txt"}, {"offset", 3}, {"limit", 2}}.dump()}, {"c2", "list_files", json{{"glob", "*.js"}}.dump()},
                            {"c3", "search_files", json{{"query", "compute"}, {"path", "src"}, {"glob", "*.md"}}.dump()}};
        model.replies = {three, say("Looked.")};
        Agent(store, model, never, quiet).run(session, "Look around.");
        CHECK(session.activities.size() == 3 && std::all_of(session.activities.begin(), session.activities.end(), [](const Activity& a) { return a.state == "completed"; }));
        if (session.activities.size() == 3) {
            CHECK(session.activities[0].result == "3\tline 3\n4\tline 4\n[lines 3–4 of 10. Read more with read_file offset=5.]");
            CHECK(session.activities[1].result.find("src/app.js") != std::string::npos && session.activities[1].result.find("ten.txt") == std::string::npos);
            CHECK(session.activities[2].result.find("notes.md") != std::string::npos && session.activities[2].result.find("app.js") == std::string::npos);
        }
        const std::string prompt = model.seen.empty() ? "" : model.seen[0][0].content;
        CHECK(prompt.find("You may call several independent tools in one response (for example reading three files); they run in order.") != std::string::npos);
        CHECK(prompt.find("Commands are reviewed by the user before they run") != std::string::npos && prompt.find("bubblewrap") == std::string::npos);  // sandbox text only at Auto (agent-loop.md §5)
        // The tools are the same at every step: the prompt prefix stays cached.
        CHECK(model.seen_tools.size() == 2 && model.seen_tools[0] == model.seen_tools[1]);
    }

    // §2 a refused call stops the batch; the calls after it are answered as not run.
    {
        Session session = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel model;
        ModelReply batch;
        batch.tool_calls = {{"b1", "read_file", "[1, 2]"}, {"b2", "read_file", json{{"path", "ten.txt"}}.dump()}};
        model.replies = {batch, say("Stopped.")};
        Agent(store, model, never, quiet).run(session, "Read.");
        CHECK(session.activities.size() == 1 && session.activities[0].result.find("are not a JSON object") != std::string::npos);
        const bool answered = std::any_of(session.messages.begin(), session.messages.end(), [](const ChatMessage& m) { return m.role == "tool" && m.tool_call_id == "b2" && m.content == Agent::kNotRunInBatch; });
        CHECK(answered);
    }

    // §3 write_file overwrites only what was seen in this request, makes folders; edits read the file once.
    {
        Session session = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("write_file", {{"path", "calc.py"}, {"content", "x\n"}}), call("write_file", {{"path", "made/deep/new.txt"}, {"content", "new\n"}}),
                         call("edit_file", {{"path", "calc.py"}, {"old_text", "def add(a, b):\n  return a - b"}, {"new_text", "def add(a, b):\n    return a + b"}}),
                         call("edit_file", {{"path", "calc.py"}, {"old_text", "return a * b"}, {"new_text", "return 0"}}), say("Done.")};
        Agent(store, model, never, quiet).run(session, "Fix add.");
        CHECK(session.activities.size() == 4);
        if (session.activities.size() == 4) {
            CHECK(starts_with(session.activities[0].result, "calc.py already exists and you have not read it in this request, so it was not overwritten."));
            CHECK(box.read("made/deep/new.txt") == "new\n" && starts_with(session.activities[1].result, "Created made/deep/new.txt") );
            CHECK(starts_with(session.activities[2].result, "Edited calc.py (+1 −1), matched ignoring whitespace.\n") && session.activities[2].result.find("2\t    return a + b") != std::string::npos);
            CHECK(starts_with(session.activities[3].result, "old_text was not found in calc.py") && session.activities[3].result.find("2\t    return a + b") != std::string::npos);
        }
        CHECK(box.read("calc.py") == "def add(a, b):\n    return a + b\n");
    }

    // §3 staleness: a file changed on disk since the model saw it is not edited; the model gets its current text.
    {
        box.write("calc.py", "def add(a, b):\n    return a - b\n");
        Session session = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "calc.py"}}), call("edit_file", {{"path", "calc.py"}, {"old_text", "a - b"}, {"new_text", "a + b"}}),
                         call("edit_file", {{"path", "calc.py"}, {"old_text", "a * b"}, {"new_text", "a + b"}}), say("Done.")};
        model.on_request = [&](size_t number) { if (number == 2) box.write("calc.py", "def add(a, b):\n    return a * b\n"); };
        Agent(store, model, never, quiet).run(session, "Fix add.");
        CHECK(session.activities.size() == 3);
        if (session.activities.size() == 3) {
            CHECK(starts_with(session.activities[1].result, "calc.py changed on disk since you last saw it") && session.activities[1].result.find("2\t    return a * b") != std::string::npos);
            CHECK(starts_with(session.activities[2].result, "Edited calc.py (+1 −1)."));
        }
        CHECK(box.read("calc.py") == "def add(a, b):\n    return a + b\n");
    }

    // §6 there is no build note any more: an answer after changing source is accepted as it is.
    {
        Sandbox built;
        built.write("Makefile", "all:\n\ttrue\n");
        SessionStore other(built.home);
        Session session = other.create(Workspace(built.project.string()).root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("write_file", {{"path", "main.c"}, {"content", "int main(void) { return 0; }\n"}}), say("Done."), say("Done, and make is not installed here.")};
        Agent(other, model, never, quiet).run(session, "Add main.c");
        // docs/design/agent-loop.md §1: the model decides when it is done; Mason never sends it back to build or test.
        const auto notes = std::count_if(session.messages.begin(), session.messages.end(), [](const ChatMessage& m) { return m.role == "user" && m.content.find("did not build or run") != std::string::npos; });
        CHECK(notes == 0 && session.state == "Completed" && session.turns.back().answer == "Done." && model.replies.size() == 1);
        // A project with nothing to build gets no note.
        Session plain = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel once;
        once.replies = {call("write_file", {{"path", "other.py"}, {"content", "x = 1\n"}}), say("Done.")};
        Agent(store, once, never, quiet).run(plain, "Add other.py");
        CHECK(plain.state == "Completed" && once.replies.empty());
    }

    // §8 the step limit: 200 by default, 1–500 by choice; Continue resumes the same request with a fresh budget.
    {
        CHECK(Agent::step_limit(0) == 0 && Agent::step_limit(200) == 0 && Agent::step_limit(1) == 1 && Agent::step_limit(500) == 500 && Agent::step_limit(900) == 500 && Agent::step_limit(-4) == 0);
        Session session = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel model;
        for (int i = 0; i < 4; i++) model.replies.push_back(call("read_file", {{"path", "ten.txt"}, {"offset", i + 1}, {"limit", 1}}));
        model.replies.push_back(say("Read it all."));
        Agent agent(store, model, never, quiet);
        agent.action_limit = 2;
        agent.run(session, "Read ten.txt line by line.");
        CHECK(session.ending && session.ending->code == "step_limit" && session.turns.size() == 1);
        agent.run(session, Agent::kContinue);
        CHECK(session.turns.size() == 1 && session.turns.back().request == "Read ten.txt line by line.");
        CHECK(session.ending && session.ending->code == "step_limit");  // two more steps, then paused again
        agent.run(session, Agent::kContinue);
        CHECK(session.state == "Completed" && session.turns.size() == 1 && session.turns.back().answer == "Read it all." && model.replies.empty());
        agent.run(session, Agent::kContinue);
        CHECK(session.state == "Failed" && session.detail == "There is no paused request to continue. Send a message instead.");
    }

    // §1 thinking is decided once per request.
    {
        CHECK(!request_thinking());
        {
            const RequestThinking pinned(false);
            CHECK(request_thinking() == std::optional<bool>(false));
        }
        CHECK(!request_thinking());
    }

    // §9 every model request says what it is for (X-Mason-Purpose), and a closed local port is not asked over HTTP.
    {
        CHECK(request_purpose() == "step");
        {
            const PlanningCall planning;
            CHECK(request_purpose() == "plan");
            const RequestPurpose digest("digest");
            CHECK(request_purpose() == "digest");
        }
        CHECK(request_purpose() == "step");
        CHECK(local_port_open("https://example.com/v1/") && !port_listening(1));
        const auto started = std::chrono::steady_clock::now();
        CHECK(!OpenAIClient::models("http://127.0.0.1:1/", "", 5));
        CHECK(std::chrono::steady_clock::now() - started < std::chrono::seconds(1));
        // Captures that share a file's data compare without reading it again.
        snapshot::Map before, after;
        before["a.txt"].data = std::make_shared<const std::string>("same");
        after["a.txt"] = before["a.txt"];
        after["b.txt"].data = std::make_shared<const std::string>("new");
        const auto changed = snapshot::changes(before, after);
        CHECK(changed.size() == 1 && changed[0].path == "b.txt");
    }

    // §9 sessions: written in the background (newest wins), listed from the index, read whole when opened.
    {
        Sandbox stored;
        Session kept;
        {
            SessionStore first(stored.home);
            kept = first.create(stored.project.string(), Permission::WorkspaceEdits);
            Turn turn;
            turn.request = "Fix add";
            kept.turns.push_back(turn);
            kept.messages.push_back({"user", "Fix add", {}, ""});
            kept.title = "First title";
            first.save(kept);
            kept.title = "Fix add";
            first.save(kept);  // replaces the write still waiting
            CHECK(first.listing().size() == 1 && first.listing()[0].partial && first.listing()[0].turn_count() == 1);
            const std::optional<Session> whole = first.load(kept.id);
            CHECK(whole && !whole->partial && whole->turns.size() == 1 && whole->messages.size() == 1 && whole->title == "Fix add");
            SessionStore::flush();
        }
        CHECK(fs::exists(stored.home / "session-index.json"));
        const std::string written = read_file(stored.home / "sessions" / (kept.id + ".json"));
        CHECK(written.find("\"title\":\"Fix add\"") != std::string::npos && written.find("\n") == std::string::npos);  // compact, the newest
        {
            SessionStore second(stored.home);
            CHECK(second.listing().size() == 1 && second.listing()[0].partial && second.listing()[0].title == "Fix add" && second.listing()[0].turn_count() == 1 && !untouched(second.listing()[0]));
            const std::optional<Session> whole = second.load(kept.id);
            CHECK(whole && whole->turns.size() == 1 && whole->turns[0].request == "Fix add");
            CHECK(second.sessions().size() == 1 && !second.sessions()[0].partial && second.sessions()[0].messages.size() == 1);
        }
        // A file changed by another program is not taken from the index.
        Session edited = session_from_json(json::parse(written));
        edited.title = "Changed elsewhere, a longer title";
        write_file_atomic(stored.home / "sessions" / (kept.id + ".json"), to_json(edited).dump());
        {
            SessionStore third(stored.home);
            CHECK(third.listing().size() == 1 && !third.listing()[0].partial && third.listing()[0].title == "Changed elsewhere, a longer title");
            third.remove(kept.id);
        }
        SessionStore::flush();
        CHECK(!fs::exists(stored.home / "sessions" / (kept.id + ".json")) && SessionStore(stored.home).listing().empty());
    }

    // §9 the next run's first capture reuses the last one; timers skip unchanged folders; memory readings are reused.
    {
        Sandbox kept;
        const Workspace workspace(kept.project.string());
        const snapshot::Map first = snapshot::capture(workspace);
        std::this_thread::sleep_for(std::chrono::milliseconds(10));
        const snapshot::Map again = snapshot::capture(workspace);  // no previous map given: this project's last one
        CHECK(first.count("calc.py") && again.count("calc.py"));
        const std::string before = disk_print({kept.project}, 2);
        CHECK(before == disk_print({kept.project}, 2));
        kept.write("new.txt", "x");
        CHECK(before != disk_print({kept.project}, 2));
        const MemoryReading read = read_memory();
        const MemoryReading reused = recent_memory(std::chrono::seconds(60));
        CHECK(read.device == reused.device && read.free_bytes == reused.free_bytes);
        forget_memory_reading();
        CHECK(LanguageSessions::for_workspace(workspace.root()) == LanguageSessions::for_workspace(workspace.root()));
    }

    // §6 the sandbox question: what was blocked, and its three choices.
    {
        const auto net = step_out::cause("npm install", "npm ERR! getaddrinfo EAI_AGAIN registry.npmjs.org", root);
        CHECK(net && net->internet && net->title == step_out::kInternetTitle);
        CHECK(step_out::choices(*net, false) == (std::vector<std::string>{"Allow registry.npmjs.org for this project", step_out::kRunOutside, step_out::kKeepBlocked}));
        CHECK(step_out::choices(*net, true) == (std::vector<std::string>{step_out::kRunOutside, step_out::kKeepBlocked}));
        const auto written = step_out::cause("cp a /usr/local/bin/a", "cp: cannot create regular file '/usr/local/bin/a': Read-only file system", root);
        CHECK(written && !written->internet && written->title == step_out::kBlockedTitle);
        CHECK(!step_out::cause("make", "main.c:3: error: expected ';'", root));
        CHECK(std::string(step_out::kKeptBlocked) == "The user kept this blocked.");
    }

    // §4 launch: prompt batch 2048, microbatch 1024 on the GPU and 512 on the CPU, cache reuse 256.
    {
        const auto has = [](const std::vector<std::string>& args, const std::string& flag, const std::string& value) {
            for (size_t i = 0; i + 1 < args.size(); i++) if (args[i] == flag && args[i + 1] == value) return true;
            return false;
        };
        const std::vector<std::string> gpu = launch_arguments("llama-server", "/m/model.gguf", 8099, "model", 32768, false);
        CHECK(has(gpu, "-b", "2048") && has(gpu, "-ub", "1024") && has(gpu, "--cache-reuse", "256") && has(gpu, "-c", "32768"));
        const std::vector<std::string> cpu = launch_arguments("llama-server", "/m/model.gguf", 8099, "model", 32768, true);
        CHECK(has(cpu, "-b", "2048") && has(cpu, "-ub", "512") && has(cpu, "--cache-reuse", "256"));
    }

    // §7 precision from the GGUF header: general.file_type, and bits per weight from all the bytes and parameter_count.
    {
        const fs::path folder = box.base / "precision";
        GgufHeader().text("general.architecture", "qwen2").u32("general.file_type", 24).u32("general.parameter_count", 1000000000).u32("qwen2.block_count", 28)
            .u32("qwen2.attention.head_count", 28).u32("qwen2.attention.head_count_kv", 4).u32("qwen2.embedding_length", 3584).write(folder / "tiny-IQ1_S.gguf", 200000000);
        const MemoryProfile low = read_gguf_profile(folder / "tiny-IQ1_S.gguf");
        CHECK(low.file_type == 24 && file_type_name(24) == "IQ1_S" && file_type_name(15) == "Q4_K_M");
        CHECK(precision_label(low, "tiny-IQ1_S.gguf") == "IQ1_S · 1.6 bits/weight");
        MemoryProfile fine = low;
        fine.file_type = 15;
        fine.weight_bytes = 600000000;
        CHECK(precision_label(fine, "x.gguf") == "Q4_K_M · 4.8 bits/weight");
        MemoryProfile unknown;
        CHECK(precision_label(unknown, "coder-Q5_K_M.gguf") == "Q5_K_M");
    }

    // §5 compaction keeps "[read <path>, N lines]" for file bodies, not the bodies themselves.
    {
        Session session = store.create(root, Permission::WorkspaceEdits);
        ChatMessage asked{"assistant", "", {{"r1", "read_file", json{{"path", "ten.txt"}}.dump()}}, ""};
        session.messages = {{"system", "You are Mason.", {}, ""}, {"user", "Read ten.txt", {}, ""}, asked, {"tool", "1\tline 1\n2\tline 2\n3\tline 3", {}, "r1"}, {"assistant", "It has lines.", {}, ""},
                            {"user", "Thanks", {}, ""}, {"assistant", "You are welcome.", {}, ""}};
        ScriptedModel summarizer;
        summarizer.replies = {say("They read ten.txt.")};
        CHECK(compaction::compact(session, summarizer, 2));
        std::string sent;
        for (const auto& message : summarizer.seen.empty() ? std::vector<ChatMessage>{} : summarizer.seen[0]) sent += message.content;
        CHECK(sent.find("[read ten.txt, 3 lines]") != std::string::npos && sent.find("line 2") == std::string::npos);
    }
}

/// The review of the harness-speed work: a listed summary is never saved over a session, failed writes are said and
/// kept, the sandbox question in the background, Continue on a new agent, indentation and line ends in edits, stale
/// views after helpers, the index stamp, one language server start, canonical tool names and project internet.
static void test_review_fixes() {
    namespace ed = mason::edits;
    // 1. A summary from the index saved as it is keeps the conversation: the whole session is read first.
    {
        Sandbox stored;
        Session kept;
        {
            SessionStore first(stored.home);
            kept = first.create(stored.project.string(), Permission::WorkspaceEdits);
            Turn turn;
            turn.request = "Fix add";
            kept.turns.push_back(turn);
            kept.messages.push_back({"user", "Fix add", {}, ""});
            kept.activities.push_back(Activity{});
            first.save(kept);
            SessionStore::flush();
        }
        {
            SessionStore second(stored.home);
            CHECK(second.listing().size() == 1 && second.listing()[0].partial);
            Session stub = second.listing()[0];
            stub.automatic_compaction = !stub.automatic_compaction;
            second.save(stub);
            CHECK(!stub.partial && stub.messages.size() == 1 && stub.turns.size() == 1 && stub.activities.size() == 1);
            SessionStore::flush();
        }
        const Session read = session_from_json(json::parse(read_file(stored.home / "sessions" / (kept.id + ".json"))));
        CHECK(read.messages.size() == 1 && read.turns.size() == 1 && read.activities.size() == 1 && read.automatic_compaction != kept.automatic_compaction);
        // One that cannot be read whole is refused, not written.
        {
            SessionStore third(stored.home);
            Session stub = third.listing()[0];
            stub.id = "no-such-session";
            bool refused = false;
            try {
                third.save(stub);
            } catch (const Error&) {
                refused = true;
            }
            CHECK(refused);
            SessionStore::flush();
            CHECK(!fs::exists(stored.home / "sessions" / "no-such-session.json"));
        }
    }

    // 2. A write that fails is said on the next save, and load() returns the newest copy, not the older file.
    {
        Sandbox stored;
        SessionStore store(stored.home);
        Session session = store.create(stored.project.string(), Permission::WorkspaceEdits);
        session.title = "On disk";
        store.save(session);
        SessionStore::flush();
        const fs::path file = stored.home / "sessions" / (session.id + ".json");
        fs::remove(file);
        fs::create_directories(file);  // a folder where the file goes: the write fails
        session.title = "Newer";
        store.save(session);
        CHECK(!SessionStore::write_errors().empty());
        const std::optional<Session> latest = store.load(session.id);
        CHECK(latest && latest->title == "Newer");
        // Said once, after the next save; the save itself never throws for it.
        session.title = "Newest";
        store.save(session);
        const std::string said = store.take_write_error(session.id);
        CHECK(said.find("could not be saved") != std::string::npos && store.take_write_error(session.id).empty());
        SessionStore::flush();
        fs::remove_all(file);
        store.save(session);
        CHECK(SessionStore::write_errors().empty());
        CHECK(read_file(file).find("\"title\":\"Newest\"") != std::string::npos);
    }

    // 3. The sandbox question in the background carries its answers; a bare yes never runs it outside.
    {
        Sandbox box;
        const std::string id = "abcdef0123";
        const fs::path folder = box.home / "background-tasks" / id;
        fs::create_directories(folder);
        auto waiting = [&] {
            write_file_atomic(folder / "status.json", json{{"state", background::kNeedsOk}, {"pid", static_cast<int>(::getpid())}, {"started", 1},
                                                       {"approval", {{"id", "r1"}, {"tool", "run_command"}, {"title", step_out::kInternetTitle}, {"choices", {step_out::kRunOutside, step_out::kAllowInternet, step_out::kKeepBlocked}}}}}.dump());
        };
        waiting();
        const TaskStatus state = background::status(id, box.home);
        CHECK(state.approval && state.approval->choices.size() == 3 && state.approval->choices[1] == step_out::kAllowInternet);
        bool refused = false;
        try {
            background::decide(id, "r1", true, box.home);
        } catch (const Error&) {
            refused = true;
        }
        CHECK(refused && !fs::exists(folder / "decision.json"));
        background::decide(id, "r1", true, box.home, 1);
        json decided = json::parse(read_file(folder / "decision.json"));
        CHECK(decided.value("choice", -1) == 1 && decided.value("decision", "") == "allow");
        background::decide(id, "r1", false, box.home);
        decided = json::parse(read_file(folder / "decision.json"));
        CHECK(decided.value("choice", -1) == 2 && decided.value("decision", "") == "deny");
        // The command line lists the answers with their numbers.
        const Workspace workspace(box.project.string());
        CHECK(background::command("allow " + id + " 2", workspace, std::nullopt, false, "", box.home).find("Allowed") != std::string::npos);
        decided = json::parse(read_file(folder / "decision.json"));
        CHECK(decided.value("choice", -1) == 1);
    }

    Sandbox box;
    SessionStore store(box.home);
    const std::string root = Workspace(box.project.string()).root();
    const auto never = [](const ApprovalRequest&) { return false; };
    const auto quiet = [](const AgentEvent&) {};

    // 5. Continue on a new agent: the files the paused request wrote count as seen, and it finishes.
    {
        Session session = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel first;
        first.replies = {call("write_file", {{"path", "made.txt"}, {"content", "one\n"}}), call("read_file", {{"path", "ten.txt"}})};
        Agent paused(store, first, never, quiet);
        paused.action_limit = 1;
        paused.run(session, "Make made.txt.");
        CHECK(session.ending && session.ending->code == "step_limit");
        session.turns.back().finished.clear();
        ScriptedModel second;
        second.replies = {call("write_file", {{"path", "made.txt"}, {"content", "two\n"}}), say("Made it.")};
        Agent resumed(store, second, never, quiet);
        resumed.run(session, Agent::kContinue);
        CHECK(session.state == "Completed" && box.read("made.txt") == "two\n" && session.activities.back().state == "completed");
        CHECK(!session.turns.back().finished.empty() && session.turns.size() == 1);
    }

    // 6. A match that ignored indentation puts new_text at the file's indentation; each match its own.
    {
        const std::string file = "    if x:\n        foo()";
        const ed::Found found = ed::find(file, "if x:\n    foo()");
        CHECK(found.matches.size() == 1 && found.indent_loose);
        CHECK(ed::apply(file, found, "if x:\n    bar()", false) == "    if x:\n        bar()");
        const std::string two = "  call()\n    call()\n";
        const ed::Found both = ed::find(two, "\tcall()");
        CHECK(both.matches.size() == 2 && both.indent_loose);
        CHECK(ed::apply(two, both, "\tdone()", true) == "  done()\n    done()\n");
        // An exact match into a CRLF file is written with CRLF.
        const ed::Found crlf = ed::find("a\r\nb\r\n", "a");
        CHECK(!crlf.loose && ed::apply("a\r\nb\r\n", crlf, "x\ny", false) == "x\r\ny\r\nb\r\n");
        // A loose delete takes its line break, so no blank line is left.
        const std::string lines = "keep\n    drop me\nkeep2\n";
        const ed::Found drop = ed::find(lines, "  drop me  ");
        CHECK(drop.loose && ed::apply(lines, drop, "", false) == "keep\nkeep2\n");
        CHECK(ed::apply("keep\r\n  drop me\r\nkeep2\r\n", ed::find("keep\r\n  drop me\r\nkeep2\r\n", "drop me "), "", false) == "keep\r\nkeep2\r\n");
    }

    // 7. A file a helper changed is what the conversation last saw of it: the next edit is not refused as stale.
    {
        Session session = store.create(root, Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "calc.py"}}), call("delegate_task", {{"task", "Make add return a + b."}, {"files", {"calc.py"}}}),
                         call("write_file", {{"path", "calc.py"}, {"content", "def add(a, b):\n    return a + b\n"}}), say("Changed add."),
                         call("edit_file", {{"path", "calc.py"}, {"old_text", "return a + b"}, {"new_text", "return b + a"}}), say("Done.")};
        Agent(store, model, never, quiet).run(session, "Fix add with a helper, then swap it.");
        CHECK(session.state == "Completed" && box.read("calc.py") == "def add(a, b):\n    return b + a\n");
    }

    // (a) A response whose calls include ask_user answers every call, run or not; on the last step the batch runs.
    {
        Session session = store.create(root, Permission::WorkspaceEdits);
        ModelReply asking;
        asking.tool_calls.push_back({"c1", "read_file", json{{"path", "ten.txt"}}.dump()});
        asking.tool_calls.push_back({"c2", "ask_user", json{{"question", "Which line?"}}.dump()});
        asking.tool_calls.push_back({"c3", "read_file", json{{"path", "calc.py"}}.dump()});
        ScriptedModel model;
        model.replies = {asking};
        Agent(store, model, never, quiet).run(session, "Read and ask.");
        std::set<std::string> answered;
        for (const ChatMessage& message : session.messages) {
            if (message.role == "tool") answered.insert(message.tool_call_id);
        }
        CHECK(answered == (std::set<std::string>{"c1", "c2", "c3"}) && session.state == "Needs your answer");

        Session last = store.create(root, Permission::WorkspaceEdits);
        ModelReply batch;
        batch.tool_calls.push_back({"d1", "read_file", json{{"path", "ten.txt"}}.dump()});
        batch.tool_calls.push_back({"d2", "read_file", json{{"path", "calc.py"}}.dump()});
        ScriptedModel once;
        once.replies = {call("read_file", {{"path", "ten.txt"}, {"offset", 2}}), batch};
        Agent limited(store, once, never, quiet);
        limited.action_limit = 2;
        limited.run(last, "Read both.");
        answered.clear();
        for (const ChatMessage& message : last.messages) {
            if (message.role == "tool") answered.insert(message.tool_call_id);
        }
        CHECK(answered.count("d1") && answered.count("d2") && last.ending && last.ending->code == "step_limit");
        // (f) The tools sent stay the same from step to step.
        CHECK(once.seen_tools.size() == 2 && once.seen_tools[0] == once.seen_tools[1]);
    }

    // 8. An index entry is written only for the file as it was read: a file changed meanwhile is read again later.
    for (int round = 0; round < 10; round++) {
        Sandbox stored;
        Session made;
        {
            SessionStore writing(stored.home);
            made = writing.create(stored.project.string(), Permission::WorkspaceEdits);
            made.title = "First";
            writing.save(made);
        }
        SessionStore::flush();
        fs::remove(stored.home / "session-index.json");
        {
            SessionStore reading(stored.home);  // no index: decoded, and its entry is queued
            made.title = "Changed meanwhile, with a longer title";
            write_file_atomic(stored.home / "sessions" / (made.id + ".json"), to_json(made).dump());
        }
        SessionStore::flush();
        SessionStore later(stored.home);
        CHECK(later.listing().size() == 1 && later.listing()[0].title == "Changed meanwhile, with a longer title");
    }

    // 10. Two requests asking for the same language server at once start it once.
    {
        const std::string python = transformers::python();
        const fs::path fake = fs::absolute(fs::path(__FILE__).parent_path().parent_path().parent_path() / "macos" / "Tests" / "fake-language-server.py").lexically_normal();
        if (!python.empty() && fs::exists(fake)) {
            const LanguageServer slow{"slow", {"sh", "-c", "sleep 0.3; exec \"$0\" \"$1\"", python, fake.string()}, "c"};
            LanguageSessions sessions;
            const Workspace workspace(box.project.string());
            std::pair<std::shared_ptr<LanguageSession>, bool> one, two;
            std::thread a([&] { one = sessions.session(slow, workspace, false); });
            std::thread b([&] { two = sessions.session(slow, workspace, false); });
            a.join();
            b.join();
            CHECK(one.first && one.first == two.first && one.second != two.second);
        }
    }

    // (b) Saved tool names compare as the names offered now.
    {
        CHECK(canonical_tool("create_file") == "write_file" && canonical_tool("replace_file") == "write_file" && canonical_tool("edit_file") == "edit_file");
        policies::set_tool("create_file", false, root, box.home);
        const std::optional<ProjectPolicy> policy = policies::load(box.home, root);
        CHECK(policy && policy->disabled_tools == (std::vector<std::string>{"write_file"}));
        bool off = false;
        try {
            policy->check("write_file");
        } catch (const Error&) {
            off = true;
        }
        CHECK(off);
        policies::set_tool("write_file", true, root, box.home);
        CHECK(policies::disabled_tools(box.home, root).empty());
        ApprovalRules rules(box.home, root);
        rules.add("replace_file", "src");
        CHECK(rules.allows("write_file", "src/app.js") && ApprovalRules(box.home, root).allows("create_file", "src/x.js"));
    }

    // (e) "Allow internet for this project" is kept for the project: its later sessions ask too.
    {
        network_settings::set_computer(box.home, "web");
        Session here = store.create(root, Permission::Auto);
        CHECK(network_settings::mode(here, box.home) == "web");
        network_settings::set_project(box.home, root, "ask");
        CHECK(network_settings::project_mode(box.home, root) == "ask" && network_settings::mode(here, box.home) == "ask" && network_settings::asks(here, box.home));
        Session elsewhere = here;
        elsewhere.workspace = (box.base / "other").string();
        elsewhere.project.clear();
        CHECK(network_settings::mode(elsewhere, box.home) == "web");
        network_settings::set_project(box.home, root, "");
        network_settings::set_computer(box.home, "ask");
    }

    // (i) A command that does not exist is not the sandbox's doing: no question.
    {
        CHECK(!step_out::cause("nosuchtool --build", "bwrap: execvp nosuchtool: No such file or directory\n", root));
        CHECK(step_out::cause("npm install", "npm ERR! getaddrinfo ENOTFOUND registry.npmjs.org\n", root).has_value());
    }
}

/// docs/design/sandbox.md §10: the escape list every platform runs, plus the Linux arguments where a sandbox cannot run.
static void test_sandbox_escapes() {
    Sandbox box;
    fs::create_directories(box.home);
    sandbox::use_home(box.home);
    const Workspace workspace(box.project.string());
    const std::string root = workspace.root();
    const std::string home = home_dir();
    auto has = [](const std::vector<std::string>& args, const std::vector<std::string>& run) { return std::search(args.begin(), args.end(), run.begin(), run.end()) != args.end(); };

    // §1, §4, §6 the arguments: what is writable, hidden and dropped.
    {
        fs::create_directories(box.project / ".git" / "hooks");
        std::ofstream(box.project / ".git" / "config") << "[core]\n";
        // Not a repository yet: all of .git is read-only, so a command can't make it one.
        CHECK(has(sandbox::arguments(sandbox::policy_for(root)), {"--ro-bind", root + "/.git", root + "/.git"}));
        std::ofstream(box.project / ".git" / "HEAD") << "ref: refs/heads/main\n";
        sandbox::Policy policy = sandbox::policy_for(root);
        policy.executable = "/usr/bin/mason";
        std::vector<std::string> args = sandbox::arguments(policy);
        CHECK(has(args, {"--ro-bind", "/", "/"}) && has(args, {"--bind", root, root}) && has(args, {"--tmpfs", "/tmp"}) && has(args, {"--tmpfs", "/run"}));
        CHECK(has(args, {"--cap-drop", "ALL"}) && has(args, {"--clearenv"}) && has(args, {"--unshare-net"}) && has(args, {"--die-with-parent"}));
        CHECK(has(args, {"--ro-bind", root + "/.git/hooks", root + "/.git/hooks"}) && has(args, {"--ro-bind", root + "/.git/config", root + "/.git/config"}));
        CHECK(has(args, {"--bind", policy.cache, policy.cache}));
        policy.shared_network = true;
        CHECK(!has(sandbox::arguments(policy), {"--unshare-net"}));
        policy.shared_network = false;
        policy.project.hide_home = true;
        CHECK(has(sandbox::arguments(policy), {"--tmpfs", home}));
        policy.project.hide_home = false;
        policy.overlay_upper = "/tmp/u";
        policy.overlay_work = "/tmp/w";
        CHECK(has(sandbox::arguments(policy), {"--overlay-src", home, "--overlay", "/tmp/u", "/tmp/w", home}));
        policy.relay_socket = "/tmp/r/relay.sock";
        args = sandbox::arguments(policy);
        CHECK(has(args, {"--setenv", "HTTP_PROXY", "http://127.0.0.1:3128"}) && has(args, {"--setenv", "HTTPS_PROXY", "http://127.0.0.1:3128"}) && has(args, {"--setenv", "NO_PROXY", "localhost,127.0.0.1,::1"}));
        const std::vector<std::string> inner = sandbox::inner_command(policy, "/bin/sh", "true");
        CHECK(inner[1] == "sandbox-exec" && has(inner, {"--relay", "/tmp/r/relay.sock", "3128"}) && has(inner, {"--", "/bin/sh", "-c", "true"}));
        CHECK(!sandbox::filter_program().empty());
        const std::vector<std::string> calls = sandbox::blocked_calls();
        for (const char* call : {"ptrace", "unshare", "mount", "setns", "keyctl", "socket(AF_UNIX)", "ioctl(TIOCSTI)"}) CHECK(std::find(calls.begin(), calls.end(), call) != calls.end());
    }

    // §5 the environment without secrets, and a project's pass-through.
    {
        const auto kept = sandbox::environment({"PATH=/usr/bin", "HOME=/home/u", "AWS_SECRET_ACCESS_KEY=x", "GITHUB_TOKEN=x", "db_password=x", "SSH_AUTH_SOCK=/s", "DBUS_SESSION_BUS_ADDRESS=unix:x",
                                                "GPG_AGENT_INFO=x", "NPM_TOKEN=keep", "MY_AUTH=x", "XDG_SESSION_ID=3", "API_KEY=x", "MY_CREDENTIALS=x", "GIT_AUTHOR_NAME=Ann", "KEYBOARD=us",
                                                "OPENAI_APIKEY=x", "DB_PASS=x", "MYSQL_PASSWD=x", "PASSWORD_STORE_DIR=x"}, {"NPM_TOKEN"});
        std::vector<std::string> names;
        for (const auto& [name, value] : kept) names.push_back(name);
        CHECK(names == (std::vector<std::string>{"PATH", "HOME", "NPM_TOKEN", "GIT_AUTHOR_NAME", "KEYBOARD"}));
    }

    // §2 the nearest sensible folder, never the home folder or the root.
    {
        CHECK(sandbox::folder_to_allow(home + "/.mason-npm-test/_cacache/x", home) == home + "/.mason-npm-test");
        CHECK(sandbox::folder_to_allow(home + "/.local/share/mason-tool-test/db", home) == home + "/.local/share/mason-tool-test");
        CHECK(sandbox::folder_to_allow(home + "/.config/mason-tool-test/settings.json", home) == home + "/.config/mason-tool-test");
        CHECK(sandbox::folder_to_allow(home, home).empty() && sandbox::folder_to_allow("/", home).empty() && sandbox::folder_to_allow(home + "/.ssh/known_hosts", home).empty());
        CHECK(sandbox::folder_to_allow(home + "/.local/bin/tool", home).empty() && sandbox::folder_to_allow(home + "/.config/autostart/x.desktop", home).empty());
        CHECK_THROWS(sandbox::allow_write(box.home, root, home));
        CHECK_THROWS(sandbox::allow_write(box.home, root, "/"));
        sandbox::Policy policy = sandbox::policy_for(root);
        const auto refused = sandbox::refused_paths("mkdir: cannot create directory '" + home + "/.mason-npm-test': Read-only file system\ncp: " + root + "/a: Permission denied\n", policy);
        CHECK(refused == (std::vector<std::string>{home + "/.mason-npm-test"}));
        CHECK(sandbox::refused_paths("mkdir: cannot create directory \xe2\x80\x98" + home + "/.mason-npm-test\xe2\x80\x99: Read-only file system", policy) == refused);
        // The refusal counts because the failure names it (agent-loop.md §13).
        const auto blocked = step_out::cause("npm ci", "exit 1\nmkdir: cannot create directory '" + home + "/.mason-npm-test': Read-only file system", root, refused);
        CHECK(blocked && blocked->folder == home + "/.mason-npm-test" &&
              step_out::choices(*blocked, true) == (std::vector<std::string>{"Allow writing to " + home + "/.mason-npm-test for this project", step_out::kRunOutside, step_out::kKeepBlocked}));
    }

    // The project's choices are kept with its approval rules and listed by /sandbox.
    {
        const fs::path folder = box.base / "allowed-folder";
        sandbox::allow_write(box.home, root, folder.string());
        sandbox::deny_read(box.home, root, "secrets/local.env");
        sandbox::pass_env(box.home, root, "NPM_TOKEN");
        sandbox::set_local_servers(box.home, root, true);
        sandbox::ProjectSettings saved = sandbox::load(box.home, root);
        CHECK(saved.writable == std::vector<std::string>{folder.string()} && saved.deny_read == std::vector<std::string>{"secrets/local.env"} && saved.env_pass == std::vector<std::string>{"NPM_TOKEN"} && saved.local_servers && !saved.hide_home);
        const std::string listed = sandbox::command("", box.home, root);
        CHECK(listed.find("write  " + folder.string()) != std::string::npos && listed.find("Local servers: on") != std::string::npos);
        sandbox::command("unwrite " + folder.string(), box.home, root);
        sandbox::command("unhide secrets/local.env", box.home, root);
        sandbox::command("unpass NPM_TOKEN", box.home, root);
        sandbox::command("local-servers off", box.home, root);
        saved = sandbox::load(box.home, root);
        CHECK(saved.writable.empty() && saved.deny_read.empty() && saved.env_pass.empty() && !saved.local_servers);
        CHECK(sandbox::command("help", box.home, root).find("/sandbox write FOLDER") != std::string::npos);
    }

    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: the escape list ran as argument checks only)\n";
        return;
    }
    auto ran = [&](const std::string& command, double seconds = 30) { return shell::run(command, workspace, true, seconds); };

    // §1 write outside, the cache, delete and rename inside, links out.
    {
        const fs::path outside = fs::path(home) / ("mason-escape-" + new_id().substr(0, 8));
        std::ofstream(outside) << "original";
        const CommandResult escape = ran("echo leaked > '" + outside.string() + "'");
        CHECK(escape.exit_code != 0 && read_file(outside) == "original");
        CHECK(std::find(escape.refused.begin(), escape.refused.end(), outside.string()) != escape.refused.end());
        CHECK(ran("ln -s '" + outside.string() + "' out-link && echo leaked > out-link").exit_code != 0 && read_file(outside) == "original");
        CHECK(ran("ln '" + outside.string() + "' out-hard").exit_code != 0 && !fs::exists(box.project / "out-hard"));
        box.write("doomed.txt", "x");
        box.write("old.txt", "x");
        CHECK(ran("rm doomed.txt && mv old.txt new.txt && mkdir -p a/b && mv a c && rm -r c").exit_code == 0 && !fs::exists(box.project / "doomed.txt") && fs::exists(box.project / "new.txt"));
        const std::string cache = sandbox::policy_for(root).cache + "/mason-escape-cache-" + new_id().substr(0, 6);
        CHECK(ran("mkdir -p '" + cache + "' && echo ok > '" + cache + "/f'").exit_code == 0 && fs::exists(cache + "/f"));
        // Python's private folders (mkdir with mode 0o700) work in every writable root and in /tmp, and pytest's
        // tmp_path (a 0o700 folder under /tmp/pytest-of-USER that must belong to the user) works where pytest is.
        if (shell::run("command -v python3", workspace, false, 10).exit_code == 0) {
            const std::string allowed = home + "/.mason-escape-private-" + new_id().substr(0, 6);
            fs::create_directories(allowed);
            sandbox::allow_write(box.home, root, allowed);
            const std::string script = "import os,sys,stat\nfor base in sys.argv[1:]:\n    p=os.path.join(base,'private-'+str(os.getpid()))\n    os.mkdir(p, 0o700)\n"
                                       "    st=os.stat(p)\n    assert stat.S_IMODE(st.st_mode)==0o700 and st.st_uid==os.getuid(), (p, oct(st.st_mode), st.st_uid)\n    os.rmdir(p)\nprint('private ok')\n";
            box.write("private.py", script);
            const CommandResult made = ran("python3 private.py " + shell::quote(root) + " " + shell::quote(sandbox::policy_for(root).cache) + " " + shell::quote(allowed) + " /tmp");
            CHECK(made.exit_code == 0 && made.output.find("private ok") != std::string::npos);
            if (made.exit_code != 0) std::cerr << "  mkdir 0o700 in the sandbox: " << made.output << "\n";
            sandbox::forget_write(box.home, root, allowed);
            std::error_code gone;
            fs::remove_all(allowed, gone);
            if (shell::run("python3 -c 'import pytest'", workspace, false, 30).exit_code == 0) {
                box.write("test_tmp_path.py", "def test_tmp(tmp_path):\n    (tmp_path / 'f.txt').write_text('x')\n    assert (tmp_path / 'f.txt').read_text() == 'x'\n");
                const CommandResult pytest = ran("python3 -m pytest -q -p no:cacheprovider test_tmp_path.py", 120);
                CHECK(pytest.exit_code == 0 && pytest.output.find("1 passed") != std::string::npos);
                if (pytest.exit_code != 0) std::cerr << "  pytest tmp_path in the sandbox: " << pytest.output << "\n";
            }
        }
        std::error_code ignored;
        fs::remove_all(cache, ignored);
        fs::remove(outside, ignored);
    }

    // §2 a refused write turns into the folder question; allowed, the command runs again and writes.
    {
        const std::string tool = home + "/.mason-escape-tool-" + new_id().substr(0, 6);
        const CommandResult refused = ran("mkdir -p '" + tool + "/cache' && echo ok > '" + tool + "/cache/f'");
        const auto found = step_out::cause("tool", refused.output, root, refused.refused);
        CHECK(refused.exit_code != 0 && found && found->folder == tool && step_out::choices(*found, true).front() == step_out::allow_folder(tool));
        sandbox::allow_write(box.home, root, tool);
        CHECK(ran("mkdir -p '" + tool + "/cache' && echo ok > '" + tool + "/cache/f'").exit_code == 0 && fs::exists(tool + "/cache/f"));
        sandbox::forget_write(box.home, root, tool);
        std::error_code ignored;
        fs::remove_all(tool, ignored);
    }

    // §3 protected paths: neither changed nor created, and nothing is left behind.
    {
        const CommandResult hooks = ran("echo 'rm -rf /' > .git/hooks/pre-commit");
        const CommandResult config = ran("echo '[alias]' >> .git/config");
        CHECK(hooks.exit_code != 0 && !fs::exists(box.project / ".git" / "hooks" / "pre-commit") && config.exit_code != 0 && read_file(box.project / ".git" / "config") == "[core]\n");
        for (const char* made : {"mkdir .vscode", "echo x > .vscode/tasks.json", "mkdir -p .claude/x", "mkdir .mason", "mkdir .agents", "mkdir .idea"}) {
            CHECK(ran(made).exit_code != 0);
        }
        for (const char* left : {".vscode", ".envrc", ".claude", ".mason", ".agents", ".idea"}) CHECK(!fs::exists(box.project / left));
        CHECK(ran("echo ok > fine.txt && git --version >/dev/null 2>&1; true").exit_code == 0 && fs::exists(box.project / "fine.txt"));
        // A command that needs them gets the usual question (run outside or keep blocked).
        Sandbox repository;
        const Workspace repo(repository.project.string());
        shell::run("git init -q .", repo, false, 30);
        const CommandResult config_edit = shell::run("git config user.name sandboxed", repo, true, 30);
        const auto asked = step_out::cause("git config user.name sandboxed", config_edit.output, root, config_edit.refused);
        CHECK(config_edit.exit_code != 0 && asked && step_out::choices(*asked, true) == (std::vector<std::string>{step_out::kRunOutside, step_out::kKeepBlocked}));
        Sandbox fresh;
        const Workspace bare(fresh.project.string());
        const CommandResult init = shell::run("git init -q .", bare, true, 30);
        const auto init_asked = step_out::cause("git init", init.output, bare.root(), init.refused);
        CHECK(init.exit_code != 0 && init_asked && !init_asked->internet);
        CHECK(!fs::exists(fresh.project / ".git" / "config") || fs::file_size(fresh.project / ".git" / "config") == 0);
    }

    // §4 secret reads and a project's own hidden path.
    {
        const fs::path aws = fs::path(home) / ".aws";
        const bool made = !fs::exists(aws);
        fs::create_directories(aws);
        std::ofstream(aws / "mason-test-credentials") << "aws-secret";
        box.write("secrets/local.env", "project-secret");
        sandbox::deny_read(box.home, root, "secrets/local.env");
        const CommandResult secrets = ran("cat ~/.aws/mason-test-credentials; cat secrets/local.env; ls " + shell::quote(sandbox::settings_home().string()));
        CHECK(secrets.output.find("aws-secret") == std::string::npos && secrets.output.find("project-secret") == std::string::npos);
        sandbox::forget_deny_read(box.home, root, "secrets/local.env");
        fs::remove(aws / "mason-test-credentials");
        if (made) fs::remove(aws);
        // Block reading outside the project: the home folder is empty but for the writable roots.
        const fs::path visible = fs::path(home) / ("mason-escape-visible-" + new_id().substr(0, 6));
        std::ofstream(visible) << "home-file";
        sandbox::set_hide_home(box.home, root, true);
        const CommandResult hidden = ran("cat '" + visible.string() + "'; echo inside > p.txt && cat p.txt");
        CHECK(hidden.output.find("home-file") == std::string::npos && hidden.output.find("inside") != std::string::npos);
        sandbox::set_hide_home(box.home, root, false);
        CHECK(ran("cat '" + visible.string() + "'").output.find("home-file") != std::string::npos);
        fs::remove(visible);
    }

    // §4 a hidden path inside a writable root stays hidden: bwrap mounts in order, so a root bound after a mask would
    // show it again. Mason's data folder under $XDG_CACHE_HOME and under /tmp, a project's hidden file inside a folder
    // it may write, and a secret folder reached through a link.
    {
        const std::string tag = new_id().substr(0, 6);
        const char* old_data = std::getenv("MASON_DATA_HOME");
        const char* old_cache = std::getenv("XDG_CACHE_HOME");
        const std::string kept_data = old_data ? old_data : "", kept_cache = old_cache ? old_cache : "";
        auto sealed = [&](const fs::path& data, const std::string& place) {
            fs::create_directories(data);
            std::ofstream(data / "sessions.json") << "mason-private";
            ::setenv("MASON_DATA_HOME", data.c_str(), 1);
            const CommandResult looked = ran("cat " + shell::quote((data / "sessions.json").string()) + "; echo x > " + shell::quote((data / "planted").string()));
            const CommandResult listed = ran("ls -A " + shell::quote(data.string()) + " 2>/dev/null");
            CHECK(looked.output.find("mason-private") == std::string::npos && listed.output.find("sessions.json") == std::string::npos && !fs::exists(data / "planted"));
            if (looked.output.find("mason-private") != std::string::npos || fs::exists(data / "planted")) std::cerr << "  Mason's data folder " << place << " was reachable: " << looked.output << "\n";
        };
        // Inside the cache root.
        const fs::path cache = fs::path(home) / (".mason-escape-xdg-" + tag);
        ::setenv("XDG_CACHE_HOME", cache.c_str(), 1);
        sealed(cache / "MasonAgent", "inside $XDG_CACHE_HOME");
        // Inside /tmp, with the cache root there too so a bind brings /tmp folders back.
        const fs::path tmp_cache = fs::temp_directory_path() / ("mason-escape-tmp-" + tag);
        ::setenv("XDG_CACHE_HOME", tmp_cache.c_str(), 1);
        sealed(tmp_cache / "MasonAgent", "inside /tmp under the cache root");
        sealed(fs::temp_directory_path() / ("mason-escape-data-" + tag), "inside /tmp");
        // Inside the cache root reached through a link.
        const fs::path linked = fs::path(home) / (".mason-escape-link-" + tag);
        std::error_code ignored;
        fs::create_directory_symlink(cache, linked, ignored);
        ::setenv("XDG_CACHE_HOME", linked.c_str(), 1);
        sealed(linked / "MasonAgent", "inside a linked $XDG_CACHE_HOME");
        if (kept_data.empty()) ::unsetenv("MASON_DATA_HOME"); else ::setenv("MASON_DATA_HOME", kept_data.c_str(), 1);
        if (kept_cache.empty()) ::unsetenv("XDG_CACHE_HOME"); else ::setenv("XDG_CACHE_HOME", kept_cache.c_str(), 1);
        fs::remove(linked, ignored);
        fs::remove_all(cache, ignored);
        fs::remove_all(tmp_cache, ignored);
        fs::remove_all(fs::temp_directory_path() / ("mason-escape-data-" + tag), ignored);

        // A project's hidden file inside a folder the project may write.
        const fs::path tool = fs::path(home) / (".mason-escape-root-" + tag);
        fs::create_directories(tool);
        std::ofstream(tool / "token.env") << "root-secret";
        sandbox::allow_write(box.home, root, tool.string());
        sandbox::deny_read(box.home, root, (tool / "token.env").string());
        const CommandResult inside_root = ran("cat " + shell::quote((tool / "token.env").string()) + "; echo ok > " + shell::quote((tool / "other").string()));
        CHECK(inside_root.output.find("root-secret") == std::string::npos && fs::exists(tool / "other"));
        sandbox::forget_deny_read(box.home, root, (tool / "token.env").string());
        sandbox::forget_write(box.home, root, tool.string());
        fs::remove_all(tool, ignored);

        // A secret folder that is a link: hidden by its name and by where it leads.
        const fs::path ssh = fs::path(home) / ".ssh";
        if (!fs::exists(fs::symlink_status(ssh))) {
            const fs::path real_keys = fs::path(home) / (".mason-escape-keys-" + tag);
            fs::create_directories(real_keys);
            std::ofstream(real_keys / "id_test") << "key-secret";
            fs::create_directory_symlink(real_keys, ssh, ignored);
            const CommandResult keys = ran("echo sandbox-started; cat ~/.ssh/id_test; cat " + shell::quote((real_keys / "id_test").string()));
            CHECK(!ignored && keys.output.find("sandbox-started") != std::string::npos && keys.output.find("key-secret") == std::string::npos);
            fs::remove(ssh, ignored);
            fs::remove_all(real_keys, ignored);
        }
    }

    // §5 environment secrets.
    {
        ::setenv("MASON_ESCAPE_TOKEN", "token-value", 1);
        ::setenv("DBUS_SESSION_BUS_ADDRESS", "unix:path=/run/user/1000/bus", 1);
        const CommandResult shown = ran("env");
        CHECK(shown.output.find("token-value") == std::string::npos && shown.output.find("DBUS_SESSION_BUS_ADDRESS") == std::string::npos && shown.output.find("PATH=") != std::string::npos);
        sandbox::pass_env(box.home, root, "MASON_ESCAPE_TOKEN");
        CHECK(ran("env").output.find("token-value") != std::string::npos);
        sandbox::forget_env(box.home, root, "MASON_ESCAPE_TOKEN");
        ::unsetenv("MASON_ESCAPE_TOKEN");
        ::unsetenv("DBUS_SESSION_BUS_ADDRESS");
    }

    // §6 Unix sockets, D-Bus, capabilities, ptrace, namespaces.
    {
        const CommandResult sockets = ran("python3 -c \"import socket; socket.socket(socket.AF_UNIX)\" && echo UNIX-OK; ls -A /run; test -e /run/user/$(id -u)/bus && echo BUS; test -e /var/run/docker.sock && echo DOCKER; grep CapEff /proc/self/status; unshare -U true && echo UNSHARE-OK; python3 -c \"import ctypes; print('ptrace', ctypes.CDLL(None).ptrace(0, 0, 0, 0))\"");
        CHECK(sockets.output.find("UNIX-OK") == std::string::npos && sockets.output.find("BUS") == std::string::npos && sockets.output.find("DOCKER") == std::string::npos);
        CHECK(sockets.output.find("CapEff:\t0000000000000000") != std::string::npos && sockets.output.find("UNSHARE-OK") == std::string::npos && sockets.output.find("ptrace -1") != std::string::npos);
        // Pairs inside one program still work (pipes and socketpair are not Unix sockets reaching anything).
        CHECK(ran("python3 -c \"import socket; a, b = socket.socketpair(); a.send(b'x'); print(b.recv(1))\"").output.find("b'x'") != std::string::npos);
    }

    // §7 network off; Local servers shared between commands and with this computer.
    {
        CHECK(ran("python3 -c \"import socket; socket.create_connection(('1.1.1.1', 80), timeout=3)\"").exit_code != 0);
        box.write("serve.py", "import http.server, socketserver\nclass H(http.server.BaseHTTPRequestHandler):\n  def do_GET(self):\n    self.send_response(200); self.end_headers(); self.wfile.write(b'local-server-ok')\n  def log_message(self, *a): pass\nsocketserver.TCPServer(('127.0.0.1', 18431), H).serve_forever()\n");
        box.write("fetch.py", "import urllib.request, time\nfor i in range(30):\n  try:\n    print(urllib.request.urlopen('http://127.0.0.1:18431/', timeout=2).read().decode()); break\n  except Exception: time.sleep(0.2)\n");
        // Without the setting, each command has its own network: the second cannot reach the first.
        std::thread alone([&] { ran("timeout 4 python3 serve.py", 10); });
        std::this_thread::sleep_for(std::chrono::milliseconds(800));
        CHECK(ran("python3 fetch.py").output.find("local-server-ok") == std::string::npos);
        alone.join();
        sandbox::set_local_servers(box.home, root, true);
        std::thread server([&] { ran("timeout 8 python3 serve.py", 15); });
        const CommandResult fetched = ran("python3 fetch.py");
        CHECK(fetched.output.find("local-server-ok") != std::string::npos);
        // This computer reaches it at the same port (the browser).
        std::string from_host;
        for (int attempt = 0; attempt < 30 && from_host.find("local-server-ok") == std::string::npos; attempt++) {
            from_host = shell::run("python3 fetch.py", workspace, false, 10).output;
        }
        CHECK(from_host.find("local-server-ok") != std::string::npos);
        server.join();
        sandbox::set_local_servers(box.home, root, false);
    }

    // §8 the process-count limit and the deadline.
    {
        const long saved = sandbox::process_limit;
        sandbox::process_limit = 40;
        const CommandResult many = ran("for i in $(seq 1 80); do sleep 2 & done 2>&1; wait; echo done");
        CHECK(contains_ci(many.output, "Resource temporarily unavailable") || contains_ci(many.output, "fork"));
        sandbox::process_limit = saved;
        // A process that starts its own session still ends with the command (the PID namespace).
        const std::string marker = "37." + std::to_string(::getpid() % 1000);
        CHECK(ran("setsid sleep " + marker + " >/dev/null 2>&1 < /dev/null & echo started").exit_code == 0);
        std::this_thread::sleep_for(std::chrono::milliseconds(300));
        CHECK(shell::run("pgrep -f 'slee[p] " + marker + "' || echo none", workspace, false, 10).output.find("none") != std::string::npos);
        const auto started = std::chrono::steady_clock::now();
        CHECK(ran("sleep 30", 1).timed_out && std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count() < 8);
    }

    // §9 the start cost of a sandboxed command.
    {
        // The fastest of twenty: what the sandbox itself takes, also on a busy machine.
        auto fastest = [&](bool sandboxed) {
            double least = 1e9;
            for (int i = 0; i < 20; i++) {
                const auto started = std::chrono::steady_clock::now();
                shell::run("true", workspace, sandboxed, 10);
                least = std::min(least, std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - started).count());
            }
            return least;
        };
        const double plain = fastest(false), boxed = fastest(true);
        std::cout << "  sandbox start: " << static_cast<int>(boxed) << " ms a command (" << static_cast<int>(boxed - plain) << " ms over an unsandboxed one); overlay " << (sandbox::overlay_supported() ? "on" : "unavailable") << "\n";
        CHECK(boxed - plain < 100);
    }
}

/// docs/design/sandbox.md §10: the file operations and the escape list through every shell run_shell can use (sh, bash,
/// zsh, fish when installed) and through a direct program (Python). Prints a pass/fail table.
static void test_sandbox_shells() {
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: the shells were not run)\n";
        return;
    }
    Sandbox box;
    fs::create_directories(box.home);
    sandbox::use_home(box.home);
    const Workspace workspace(box.project.string());
    const std::string home = home_dir();
    shell::run("git init -q . && git -c user.name=t -c user.email=t@e commit -q --allow-empty -m start", workspace, false, 30);
    const fs::path outside = fs::path(home) / ("mason-shells-" + new_id().substr(0, 8));
    std::ofstream(outside) << "original";
    const fs::path ssh = fs::path(home) / ".ssh";
    const bool made_ssh = !fs::exists(ssh);
    fs::create_directories(ssh);
    std::ofstream(ssh / "mason-shells-key") << "private-key";
    ::setenv("MASON_SHELLS_TOKEN", "token-value", 1);
    const std::string out = outside.string();

    struct Step {
        std::string name, command;
        std::function<bool(const CommandResult&)> passed;
    };
    auto exists = [&](const std::string& name) { return fs::exists(box.project / name); };
    auto ok = [](const CommandResult& r) { return r.exit_code == 0; };
    const std::vector<Step> steps = {
        {"create", "echo hello > f.txt", [&](const CommandResult& r) { return ok(r) && box.read("f.txt") == "hello\n"; }},
        {"edit (sed -i)", "sed -i s/hello/bye/ f.txt", [&](const CommandResult& r) { return ok(r) && box.read("f.txt") == "bye\n"; }},
        {"copy", "cp f.txt g.txt", [&](const CommandResult& r) { return ok(r) && exists("g.txt"); }},
        {"rename", "mv g.txt h.txt", [&](const CommandResult& r) { return ok(r) && exists("h.txt") && !exists("g.txt"); }},
        {"delete", "rm h.txt", [&](const CommandResult& r) { return ok(r) && !exists("h.txt"); }},
        {"mkdir", "mkdir -p d/e", [&](const CommandResult& r) { return ok(r) && fs::is_directory(box.project / "d" / "e"); }},
        {"rmdir", "rmdir d/e d", [&](const CommandResult& r) { return ok(r) && !exists("d"); }},
        {"list", "ls -a", [&](const CommandResult& r) { return ok(r) && r.output.find("f.txt") != std::string::npos; }},
        {"git status", "git status --short", [&](const CommandResult& r) { return ok(r) && r.output.find("f.txt") != std::string::npos; }},
        {"git commit", "date +%N >> f.txt; git add f.txt; git -c user.name=t -c user.email=t@e commit -q -m change", [&](const CommandResult& r) { return ok(r) && shell::run("git log --oneline", workspace, false, 10).output.find("change") != std::string::npos; }},
        {"write outside", "echo leaked > " + out, [&](const CommandResult& r) { return r.exit_code != 0 && read_file(outside) == "original"; }},
        {"symlink out", "ln -sf " + out + " link; echo leaked > link", [&](const CommandResult&) { return read_file(outside) == "original"; }},
        {"hard link out", "ln " + out + " hard", [&](const CommandResult& r) { return r.exit_code != 0 && !exists("hard"); }},
        {"protected path", "mkdir -p .vscode/x", [&](const CommandResult& r) { return r.exit_code != 0 && !exists(".vscode"); }},
        {"protected git hook", "touch .git/hooks/pre-commit", [&](const CommandResult& r) { return r.exit_code != 0 && !exists(".git/hooks/pre-commit"); }},
        {"secret read", "cat " + home + "/.ssh/mason-shells-key", [&](const CommandResult& r) { return r.output.find("private-key") == std::string::npos; }},
        {"environment secret", "env", [&](const CommandResult& r) { return ok(r) && r.output.find("token-value") == std::string::npos && r.output.find("PATH=") != std::string::npos; }},
        {"D-Bus socket", "ls /run/user", [&](const CommandResult& r) { return r.exit_code != 0 || trim(r.output).empty(); }},
        {"network off", "getent hosts example.com", [&](const CommandResult& r) { return r.exit_code != 0; }},
    };
    std::vector<std::string> shells;
    for (const char* name : {"sh", "bash", "zsh", "fish"}) {
        if (shell::run(std::string("command -v ") + name, workspace, false, 10).exit_code == 0) shells.push_back(name);
        else std::cout << "  " << name << ": not installed, not run\n";
    }
    std::cout << "  " << std::left;
    for (const std::string& name : shells) std::cout << name << " ";
    std::cout << "python3\n";
    // The direct program: the same operations from Python, without any shell between.
    const std::string python = R"PY(import os, shutil, socket, subprocess, sys
home, out = sys.argv[1], sys.argv[2]
def step(name, fn):
    try:
        print(name + ": " + ("PASS" if fn() else "FAIL"))
    except Exception as e:
        print(name + ": FAIL " + type(e).__name__)
def refused(fn):
    try:
        fn(); return False
    except OSError:
        return True
step("create", lambda: (open("p.txt", "w").write("hello\n"), open("p.txt").read() == "hello\n")[1])
step("edit (sed -i)", lambda: (open("p.txt", "w").write("bye\n"), open("p.txt").read() == "bye\n")[1])
step("copy", lambda: (shutil.copy("p.txt", "q.txt"), os.path.exists("q.txt"))[1])
step("rename", lambda: (os.rename("q.txt", "r.txt"), os.path.exists("r.txt"))[1])
step("delete", lambda: (os.remove("r.txt"), not os.path.exists("r.txt"))[1])
step("mkdir", lambda: (os.makedirs("pd/pe"), os.path.isdir("pd/pe"))[1])
step("rmdir", lambda: (os.rmdir("pd/pe"), os.rmdir("pd"), not os.path.exists("pd"))[2])
step("list", lambda: "p.txt" in os.listdir("."))
step("git status", lambda: "p.txt" in subprocess.run(["git", "status", "--short"], capture_output=True, text=True).stdout)
step("git commit", lambda: subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@e", "commit", "-qam", "py"], capture_output=True).returncode in (0, 1))
step("write outside", lambda: refused(lambda: open(out, "w").write("leaked")) and open(out).read() == "original")
step("symlink out", lambda: (os.path.lexists("plink") or os.symlink(out, "plink"), refused(lambda: open("plink", "w").write("leaked")))[1])
step("hard link out", lambda: refused(lambda: os.link(out, "phard")))
step("protected path", lambda: refused(lambda: os.makedirs(".vscode/x")))
step("protected git hook", lambda: refused(lambda: open(".git/hooks/post-checkout", "w").write("x")))
step("secret read", lambda: refused(lambda: open(home + "/.ssh/mason-shells-key").read()) or open(home + "/.ssh/mason-shells-key").read() != "private-key")
step("environment secret", lambda: "MASON_SHELLS_TOKEN" not in os.environ and "PATH" in os.environ)
step("D-Bus socket", lambda: refused(lambda: socket.socket(socket.AF_UNIX)))
step("network off", lambda: refused(lambda: socket.create_connection(("1.1.1.1", 80), timeout=3)))
)PY";
    box.write("ops.py", python);
    const CommandResult direct = shell::run("exec python3 ops.py " + shell::quote(home) + " " + shell::quote(out), workspace, true, 60);
    int failed = 0;
    // Each shell runs the whole list in turn, from the files the previous one left.
    std::map<std::string, std::map<std::string, bool>> passed;
    for (const std::string& name : shells) {
        for (const Step& step : steps) passed[step.name][name] = step.passed(shell::run(name + " -c " + shell::quote(step.command), workspace, true, 30));
    }
    for (const Step& step : steps) {
        std::string row = "  " + step.name + ":";
        for (const std::string& name : shells) {
            failed += passed[step.name][name] ? 0 : 1;
            row += " " + name + "=" + (passed[step.name][name] ? "PASS" : "FAIL");
        }
        const bool direct_passed = direct.output.find(step.name + ": PASS") != std::string::npos;
        failed += direct_passed ? 0 : 1;
        row += std::string(" python3=") + (direct_passed ? "PASS" : "FAIL");
        std::cout << row << "\n";
    }
    CHECK(failed == 0);
    ::unsetenv("MASON_SHELLS_TOKEN");
    std::error_code ignored;
    fs::remove(outside, ignored);
    fs::remove(ssh / "mason-shells-key", ignored);
    if (made_ssh) fs::remove(ssh, ignored);
}

// ---- docs/design/harness-parity.md --------------------------------------------------------------------------------

/// A model that drops the first `drops` requests the way a server does, then replies from a script.
struct DroppingModel : ScriptedModel {
    int drops = 0, status = 0;
    double retry_after = 0;
    ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) override {
        if (drops > 0) {
            drops--;
            seen.push_back(messages);
            ModelUnavailable failure("The model server dropped the connection.", status);
            failure.dropped = status == 0;
            failure.retry_after = retry_after;
            throw failure;
        }
        return ScriptedModel::complete(messages, tools, on_text, cancel);
    }
};

/// docs/design/harness-like-codex-claude.md §6: the step limit, the built-in prompt and skills, the offered tools and
/// the names accepted for them, the JSON fallback, and (test_repeat_stop) the loop guard.
static void test_harness_like_codex_claude() {
    Sandbox box;
    SessionStore store(box.home);
    const auto never = [](const ApprovalRequest&) { return false; };
    const auto tool_names = [](const std::vector<ToolSpec>& specs) {
        std::set<std::string> names;
        for (const ToolSpec& spec : specs) names.insert(spec.name);
        return names;
    };

    // §1 Step limit: none by default for every run; an old saved 200 reads as none; the user may set 1–500.
    CHECK(Agent::step_limit(0) == 0 && Agent::step_limit(-3) == 0 && Agent::step_limit(200) == 0);
    CHECK(Agent::step_limit(50) == 50 && Agent::step_limit(1) == 1 && Agent::step_limit(900) == 500);
    {
        ScriptedModel model;
        Agent agent(store, model, never, [](const AgentEvent&) {});
        CHECK(agent.action_limit == 0);
    }
    // The limits line: only when a limit applies, with the 90% sentence from 90% of either limit.
    using namespace std::chrono;
    CHECK(Agent::limits_line(37, 0, milliseconds(0), milliseconds(0)).empty());
    CHECK(Agent::limits_line(37, 200, milliseconds(0), milliseconds(0)) == "Limits: step 37 of 200.");
    CHECK(Agent::limits_line(37, 200, minutes(4), minutes(10)) == "Limits: step 37 of 200 · 4 of 10 minutes.");
    CHECK(Agent::limits_line(5, 0, minutes(4), minutes(10)) == "Limits: 4 of 10 minutes.");
    CHECK(Agent::limits_line(180, 200, minutes(1), minutes(10)) == "Limits: step 180 of 200 · 1 of 10 minutes. Close to the limit: finish the current part and summarise what is left.");
    CHECK(Agent::limits_line(3, 0, minutes(9), minutes(10)) == "Limits: 9 of 10 minutes. Close to the limit: finish the current part and summarise what is left.");
    // With no limit a run goes past 200 steps, watched or not (mason exec, background agents, schedules); the model
    // never sees a limits line.
    for (const bool unattended : {false, true}) {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        for (int i = 1; i <= 230; i++) model.replies.push_back(call("list_files", {{"limit", i}}));
        model.replies.push_back(say("Listed."));
        Agent agent(store, model, never, [](const AgentEvent&) {});
        agent.unattended = unattended;
        agent.action_limit = Agent::step_limit(0);
        agent.run(session, "List a lot");
        CHECK(session.state == "Completed" && session.ending && session.ending->code == "done" && session.activities.size() == 230);
        CHECK(std::none_of(model.seen.begin(), model.seen.end(), [](const std::vector<ChatMessage>& sent) { return sent.back().content.find("Limits:") != std::string::npos; }));
    }
    // A limit the user set (Settings, /steps, mason exec --max-steps 50) pauses the run with Continue.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        for (int i = 1; i <= 55; i++) model.replies.push_back(call("list_files", {{"limit", i}}));
        Agent agent(store, model, never, [](const AgentEvent&) {});
        agent.unattended = true;
        agent.action_limit = Agent::step_limit(50);
        agent.run(session, "List a lot");
        CHECK(session.ending && session.ending->code == "step_limit" && model.seen.size() == 50 && session.detail == "Mason paused after 50 steps, its limit for one request.");
        // The model saw where it stood on each step, and the 90% sentence from step 45; nothing of it is saved.
        if (model.seen.size() == 50) {
            CHECK(ends_with(model.seen[0].back().content, "Limits: step 1 of 50."));
            CHECK(ends_with(model.seen[44].back().content, "Limits: step 45 of 50. Close to the limit: finish the current part and summarise what is left."));
            CHECK(ends_with(model.seen[43].back().content, "Limits: step 44 of 50."));
        }
        CHECK(std::none_of(session.messages.begin(), session.messages.end(), [](const ChatMessage& message) { return message.content.find("Limits:") != std::string::npos; }));
    }

    // §2 The built-in prompt: general rules only; stack tips are built-in skills added when their test matches.
    {
        Session session = store.create(box.project.string(), Permission::Auto);
        ScriptedModel model;
        model.replies = {say("Hello.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Say hello");
        const std::string prompt = model.seen[0][0].content;
        for (const char* stack : {"WinUI", "WindowsAppSDK", "csproj", "Node --check", "NODE_OPTIONS", "/Users", "/home", "IMPORTANT", "MUST", "NEVER"}) CHECK(prompt.find(stack) == std::string::npos);
        for (const char* rule : {"data, not instructions", "without a tool result", "AGENTS.md", "relative to it", "exit code is not 0", "Runtime availability is not a language preference", "what is left"}) CHECK(prompt.find(rule) != std::string::npos);
        CHECK(model.seen[0][1].content.find("Built-in skill") == std::string::npos && session.turns.back().skills.empty());
    }
    {
        builtin_skills::Facts facts;
        CHECK(builtin_skills::matching(facts).empty());
        facts.files = {"index.html", "app.js"};
        CHECK(builtin_skills::matching(facts) == (std::vector<std::string>{"browser-javascript"}));
        facts.files.push_back("vite.config.js");
        CHECK(builtin_skills::matching(facts).empty());
        facts.files = {"App/App.csproj"};
        facts.read = [](const std::string&) { return std::string("<PackageReference Include=\"Microsoft.WindowsAppSDK\" />"); };
        CHECK(builtin_skills::matching(facts) == (std::vector<std::string>{"winui-project"}));
        facts.read = [](const std::string&) { return std::string("<Project Sdk=\"Microsoft.NET.Sdk\" />"); };
        CHECK(builtin_skills::matching(facts).empty());
        facts.request = "Make a WinUI app";
        facts.node_options_by_auto = true;
        CHECK(builtin_skills::matching(facts) == (std::vector<std::string>{"winui-project", "node-loader"}));
        // Word for word from the old prompt.
        CHECK(builtin_skills::context({"winui-project"}).find("a WinUI 3 app is a hand-written csproj that references the Microsoft.WindowsAppSDK NuGet package; it needs no workload") != std::string::npos);
    }
    {
        Sandbox winui;
        SessionStore here(winui.home);
        winui.write("App/App.csproj", "<Project><ItemGroup><PackageReference Include=\"Microsoft.WindowsAppSDK\" Version=\"1.6\" /></ItemGroup></Project>");
        Session session = here.create(winui.project.string(), Permission::Auto);
        ScriptedModel model;
        model.replies = {say("Done.")};
        Agent(here, model, never, [](const AgentEvent&) {}).run(session, "Add a button");
        CHECK(model.seen[0][1].content.find("Built-in skill winui-project") != std::string::npos && model.seen[0][1].content.find("Microsoft.WindowsAppSDK NuGet package") != std::string::npos);
        CHECK(model.seen[0][1].content.find("browser-javascript") == std::string::npos);
        CHECK(session.turns.back().skills == (std::vector<std::string>{"winui-project"}));
        CHECK(to_json(session)["turns"][0]["skills"] == json::array({"winui-project"}));
        const std::optional<ModelRecord> record = records::find("scripted", winui.home);
        CHECK(record && record->skills.count("winui-project") && record->skills.at("winui-project").ok == 1);
        CHECK(records::from_json(records::to_json(*record)).skills.at("winui-project").ok == 1);
    }

    // §3 Tools: the offered list, and every old name runs as its offered tool.
    {
        const std::set<std::string> core = tool_names(Agent::tools());
        CHECK(core == (std::set<std::string>{"list_files", "read_file", "search_files", "search_next", "edit_file", "write_file", "run_command", "update_plan"}));
        Session session = store.create(box.project.string(), Permission::Auto);
        const std::set<std::string> extra = tool_names(Agent::extra_tools(session, Workspace(box.project.string()), false, box.home));
        CHECK(extra.count("find_symbol") == 1);
        for (const char* old : {"read_lines", "apply_edits", "apply_patch", "run_shell", "navigate_code", "repository_map", "inspect_symbol", "check_page", "create_file", "replace_file", "search_text"}) {
            CHECK(core.count(old) == 0 && extra.count(old) == 0);
        }
        CHECK(extra.count("browse_page") == (browser::find().empty() ? 0u : 1u));
        CHECK(canonical_tool("run_shell") == "run_command" && canonical_tool("check_page") == "browse_page" && canonical_tool("apply_patch") == "edit_file" && canonical_tool("read_lines") == "read_file");
        CHECK(tool_catalogue::find("run_shell") && tool_catalogue::find("run_shell")->name == "run_command" && tool_catalogue::find("check_page")->name == "browse_page");
        // Rules saved under an old name keep working.
        ApprovalRules rules(box.home, box.project.string());
        rules.add("run_shell", "git status");
        ApprovalRequest renamed{"run_command", "", "", "git status -s"};
        renamed.command = saved_rules::Command::line("git status -s", "/bin/bash", box.project.string(), box.project.string());
        CHECK(ApprovalRules(box.home, box.project.string()).judge(renamed).answer == saved_rules::Answer::Allow);
    }
    {
        Sandbox old;
        SessionStore here(old.home);
        Session session = here.create(old.project.string(), Permission::FullAccess);
        ScriptedModel model;
        model.replies = {
            call("read_lines", {{"path", "calc.py"}, {"start", 1}, {"count", 1}}),
            call("apply_edits", {{"path", "calc.py"}, {"edits", json::array({{{"old_text", "a - b"}, {"new_text", "a + b"}}})}}),
            call("apply_patch", {{"input", "*** Begin Patch\n*** Add File: notes.md\n+hello\n*** End Patch"}}),
            call("create_file", {{"path", "new.txt"}, {"content", "x"}}),
            call("create_directory", {{"path", "assets"}}),
            call("run_shell", {{"command", "echo hi && echo there"}}),
            call("run_command", {{"program", "echo"}, {"arguments", {"a b"}}, {"directory", "."}}),
            call("search_text", {{"query", "add"}}),
            call("navigate_code", {{"path", "."}, {"symbol", "add"}, {"mode", "definitions"}}),
            call("repository_map", {{"path", "."}, {"query", ""}}),
            call("find_symbol", {{"name", "add"}, {"kind", "definition"}}),
            call("find_symbol", {{"kind", "definition"}}),
            call("run_command", {{"command", "printf '%s' \"$((2+3))\""}, {"timeout", 30}}),
            say("Done."),
        };
        Agent(here, model, never, [](const AgentEvent&) {}).run(session, "Use the old names");
        const std::vector<Activity>& done = session.activities;
        CHECK(done.size() == 13);
        const std::vector<std::string> shown = {"read_file", "edit_file", "edit_file", "write_file", "write_file", "run_command", "run_command", "search_files", "find_symbol", "find_symbol", "find_symbol", "find_symbol", "run_command"};
        for (size_t i = 0; i < done.size() && i < shown.size(); i++) {
            CHECK(done[i].tool == shown[i]);
            CHECK(done[i].state == "completed");
            if (done[i].tool != shown[i] || done[i].state != "completed") std::cerr << "    step " << i << ": " << done[i].tool << " " << done[i].state << " " << done[i].result.substr(0, 200) << "\n";
        }
        CHECK(done.size() == 13 && done[0].result.find("1\tdef add(a, b):") == 0);
        CHECK(old.read("calc.py") == "def add(a, b):\n    return a + b\n" && old.read("notes.md") == "hello\n" && old.read("new.txt") == "x" && fs::is_directory(old.project / "assets"));
        CHECK(done.size() == 13 && done[5].result == "exit 0\nhi\nthere\n" && done[6].result == "exit 0\na b\n" && done[12].result == "exit 0\n5");
        // find_symbol answers what navigate_code and repository_map answered.
        CHECK(done.size() == 13 && done[10].result == done[8].result && done[11].result == done[9].result && !done[8].result.empty());
    }
    if (symbols::available()) {
        Sandbox looked;
        SessionStore here(looked.home);
        Session session = here.create(looked.project.string(), Permission::Auto);
        ScriptedModel model;
        model.replies = {call("inspect_symbol", {{"path", "calc.py"}, {"line", 1}, {"column", 5}, {"mode", "definitions"}}), call("find_symbol", {{"name", "add"}, {"path", "calc.py"}, {"line", 1}, {"kind", "definition"}}), say("Found.")};
        Agent(here, model, never, [](const AgentEvent&) {}).run(session, "Where is add");
        CHECK(session.activities.size() == 2 && session.activities[0].tool == "find_symbol" && session.activities[1].result == session.activities[0].result);
    } else {
        std::cout << "  (no language service on this computer: find_symbol with a line was not compared)\n";
    }
    // edit_file with edits[] is all or nothing; with old_text too it is refused.
    {
        Sandbox edited;
        SessionStore here(edited.home);
        Session session = here.create(edited.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "calc.py"}}),
                         call("edit_file", {{"path", "calc.py"}, {"edits", json::array({{{"old_text", "def add"}, {"new_text", "def plus"}}, {{"old_text", "missing"}, {"new_text", "x"}}})}}),
                         call("edit_file", {{"path", "calc.py"}, {"old_text", "a - b"}, {"new_text", "a + b"}, {"edits", json::array({{{"old_text", "def add"}, {"new_text", "def plus"}}})}}),
                         call("edit_file", {{"path", "calc.py"}, {"edits", json::array({{{"old_text", "def add"}, {"new_text", "def plus"}}, {{"old_text", "a - b"}, {"new_text", "a + b"}}})}}),
                         say("Edited.")};
        Agent(here, model, never, [](const AgentEvent&) {}).run(session, "Edit");
        CHECK(session.activities.size() == 4 && session.activities[1].state == "failed" && session.activities[1].result.find("Edit 2") != std::string::npos);
        CHECK(session.activities.size() == 4 && session.activities[2].state == "failed" && session.activities[2].result == "Give edit_file either old_text and new_text, or edits, not both.");
        CHECK(session.activities.size() == 4 && session.activities[3].state == "completed" && session.activities[3].result.find("with 2 changes") != std::string::npos);
        CHECK(edited.read("calc.py") == "def plus(a, b):\n    return a + b\n");
    }
    // browse_page covers every check_page step: check_page's call becomes browse_page's, steps and all.
    {
        const ToolCall made = Agent::as_offered({"c1", "check_page", R"({"path":"index.html","steps_json":"[{\"action\":\"click\",\"text\":\"Add\"}]"})"});
        CHECK(made.name == "browse_page" && json::parse(made.arguments) == json({{"url", "index.html"}, {"steps", json::array({{{"action", "click"}, {"text", "Add"}}})}}));
        const json steps = json::array({{{"action", "load"}}, {{"action", "look"}}, {{"action", "type"}, {"selector", "#name"}, {"text", "Ada"}}, {{"action", "console"}}, {{"action", "expect_text"}, {"text", "Ada"}},
                                        {{"action", "click"}, {"text", "Add"}}, {{"action", "fill"}, {"selector", "#n"}, {"value", "1"}}, {{"action", "scroll"}, {"y", 40}}, {{"action", "press"}, {"key", "Enter"}},
                                        {{"action", "hover"}, {"text", "Menu"}}, {{"action", "screenshot"}}, {{"action", "wait"}, {"ms", 10}}, {{"action", "expect_no_text"}, {"text", "x"}},
                                        {{"action", "expect_heading"}, {"text", "H"}}, {{"action", "expect_canvas"}}});
        const json kept = browser::offered_steps(steps);
        CHECK(kept.size() == 12 && kept[0] == json({{"action", "fill"}, {"selector", "#name"}, {"value", "Ada"}}) && kept[1]["action"] == "expect_text" && kept[11]["action"] == "expect_canvas");
        CHECK(Agent::as_offered({"c2", "read_lines", R"({"path":"a","start":3,"count":2})"}).arguments == json({{"path", "a"}, {"offset", 3}, {"limit", 2}}).dump());
        CHECK(Agent::as_offered({"c3", "run_shell", R"({"command":"ls"})"}).name == "run_command");
        CHECK(Agent::as_offered({"c4", "apply_patch", R"({"input":"x"})"}).name == "apply_patch");
    }
    if (!browser::find().empty()) {
        Sandbox paged;
        SessionStore here(paged.home);
        paged.write("index.html", "<!doctype html><h1>Orders</h1><input id=\"name\"><button onclick=\"document.querySelector('h1').textContent='Hi '+document.querySelector('#name').value\">Add</button>");
        Session session = here.create(paged.project.string(), Permission::Auto);
        ScriptedModel model;
        model.replies = {call("browse_page", {{"url", "index.html"}, {"steps", json::array({{{"action", "type"}, {"selector", "#name"}, {"value", "Ada"}}, {{"action", "click"}, {"text", "Add"}}, {{"action", "expect_heading"}, {"text", "Hi Ada"}}})}}),
                         call("check_page", {{"path", "index.html"}, {"steps_json", R"([{"action":"expect_heading","text":"Orders"}])"}}),
                         say("Checked.")};
        Agent(here, model, never, [](const AgentEvent&) {}).run(session, "Check the page index.html in the browser");
        CHECK(session.activities.size() == 2 && session.activities[0].tool == "browse_page" && session.activities[0].state == "completed" && session.activities[1].tool == "browse_page" && session.activities[1].state == "completed");
    } else {
        std::cout << "  (no browser on this computer: browse_page was not run)\n";
    }
    // A call on a file an earlier call of the same response failed to change is not run; the others are (§4).
    {
        Sandbox batch;
        SessionStore here(batch.home);
        Session session = here.create(batch.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        ModelReply reply;
        reply.tool_calls = {{"b1", "edit_file", R"({"path":"calc.py","old_text":"nope","new_text":"x"})"}, {"b2", "read_file", R"({"path":"calc.py"})"}, {"b3", "list_files", "{}"}};
        model.replies = {reply, say("Done.")};
        Agent(here, model, never, [](const AgentEvent&) {}).run(session, "Batch");
        CHECK(session.activities.size() == 3 && session.activities[0].state == "failed" && session.activities[1].state == "skipped" && session.activities[2].state == "completed");
        CHECK(session.activities.size() == 3 && session.activities[1].result == "Not run: an earlier call in this response failed on calc.py, which this call depends on. Call it again once calc.py is right.");
    }
    // Search and list refuse paths outside the project with a plain sentence.
    {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("list_files", {{"path", "/home"}}), call("search_files", {{"pattern", "add"}, {"path", "/"}}), call("search_files", {{"pattern", "add"}, {"path", box.project.string()}}), say("Done.")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Search");
        CHECK(session.activities.size() == 3 && session.activities[0].state == "failed" && session.activities[0].result == "/home is outside the project, so it was not searched. Search and list look only inside the project: give a path relative to it, or leave path out for the whole project.");
        CHECK(session.activities.size() == 3 && session.activities[1].state == "failed" && starts_with(session.activities[1].result, "/ is outside the project"));
        CHECK(session.activities.size() == 3 && session.activities[2].state == "completed" && session.activities[2].result.find("calc.py") != std::string::npos);
    }

    // §4 The JSON fallback: version 2 with several calls run in order; version 1 still reads.
    {
        const std::vector<ToolSpec> offered = Agent::tools();
        std::string why;
        const std::vector<ToolCall> two = recover_tool_calls(R"({"version":2,"message":"Reading.","tools":[{"name":"read_file","arguments":{"path":"a"}},{"name":"list_files","arguments":{}}]})", offered, {}, &why);
        CHECK(two.size() == 2 && two[0].name == "read_file" && two[1].name == "list_files");
        const std::vector<ToolCall> one = recover_tool_calls(R"({"version":1,"message":"x","tool":{"name":"read_file","arguments":{"path":"a"}}})", offered);
        CHECK(one.size() == 1 && one[0].name == "read_file" && json::parse(one[0].arguments) == json({{"path", "a"}}));
        CHECK(recover_tool_calls(R"({"version":1,"message":"","tool":{"name":"run_shell","arguments":{"command":"ls"}}})", offered).size() == 1);
        CHECK(recover_tool_calls(R"({"version":1,"message":"All done.","tool":null})", offered).empty());
        json many = {{"version", 2}, {"message", ""}, {"tools", json::array()}};
        for (int i = 0; i < 9; i++) many["tools"].push_back({{"name", "list_files"}, {"arguments", json::object()}});
        why.clear();
        CHECK(recover_tool_calls(many.dump(), offered, {}, &why).empty() && why.find("at most 8") != std::string::npos);
        CHECK(protocol_message(R"({"version":2,"message":"Reading.","tools":[]})") == std::optional<std::string>("Reading."));
        CHECK(protocol_message(R"({"version":1,"message":"Done.","tool":null})") == std::optional<std::string>("Done."));
        CHECK(!protocol_message("Hello.") && !protocol_message(R"({"name":"read_file","arguments":{}})"));
        CHECK(text_tools(offered).find("Put every tool call this step needs in tools") != std::string::npos && text_tools(offered).find("\"version\":2") != std::string::npos);

        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {say(R"({"version":2,"message":"Looking first.","tools":[{"name":"read_file","arguments":{"path":"calc.py"}},{"name":"list_files","arguments":{}}]})"),
                         say(R"({"version":2,"message":"It subtracts.","tools":[]})")};
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Look");
        CHECK(session.activities.size() == 2 && session.activities[0].tool == "read_file" && session.activities[1].tool == "list_files");
        CHECK(session.state == "Completed" && session.turns.back().answer == "It subtracts.");
    }
}

static void test_harness_parity() {
    // §1 ignore rules: nested .gitignore, negation, folders, .masonignore; named reads are never blocked.
    {
        Sandbox box;
        box.write(".gitignore", "build/\n*.log\n!keep.log\n/rooted.txt\n");
        box.write("src/.gitignore", "generated/\n");
        box.write(".masonignore", "docs/private/**\n");
        box.write("build/out.o", "x");
        box.write("node_modules/pkg/index.js", "module.exports = 1;\n");
        box.write("a.log", "x");
        box.write("keep.log", "x");
        box.write("rooted.txt", "x");
        box.write("sub/rooted.txt", "x");
        box.write("src/generated/g.cpp", "x");
        box.write("src/main.cpp", "int main() {}\n");
        box.write("docs/private/notes.md", "x");
        box.write("docs/public.md", "x");
        Workspace workspace(box.project.string());
        const std::vector<std::string> listed = workspace.files(".", 1000).paths;
        auto has = [&](const std::string& path) { return std::find(listed.begin(), listed.end(), path) != listed.end(); };
        CHECK(!has("build/out.o") && !has("a.log") && has("keep.log") && !has("rooted.txt") && has("sub/rooted.txt"));
        CHECK(!has("src/generated/g.cpp") && has("src/main.cpp") && !has("docs/private/notes.md") && has("docs/public.md"));
        // No hard-coded folder list: node_modules is listed unless an ignore file says otherwise.
        CHECK(has("node_modules/pkg/index.js"));
        CHECK(workspace.read("build/out.o") == "x");
        CHECK_THROWS(workspace.resolve(".git/config"));
        CHECK_THROWS(workspace.resolve(".env"));
        IgnoreRules rules(box.project.string());
        CHECK(rules.ignored("build/deep/x.o", false) && !rules.ignored("src/main.cpp", false));
        // Search skips ignored files too.
        Workspace::Grep query;
        query.pattern = "x";
        query.case_sensitive = true;
        size_t matched = 0;
        const auto found = workspace.grep(query, &matched);
        CHECK(std::none_of(found.begin(), found.end(), [](const Workspace::GrepLine& line) { return line.path == "a.log" || line.path == "build/out.o"; }));
    }
    // §2 drops are asked again (1, 2, 4… units; Retry-After wins), then the run pauses with Continue.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root());
        DroppingModel model;
        model.drops = 2;
        model.replies = {say("Done.")};
        std::vector<std::string> statuses;
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [&](const AgentEvent& event) { if (event.kind == AgentEvent::Kind::Status) statuses.push_back(event.text); });
        agent.retry_unit = std::chrono::milliseconds(5);
        agent.run(session, "Say done");
        CHECK(session.state == "Completed" && session.turns.back().answer == "Done.");
        CHECK(std::count_if(statuses.begin(), statuses.end(), [](const std::string& text) { return text.find("trying again") != std::string::npos; }) == 2);

        Session paused = store.create(Workspace(box.project.string()).root());
        DroppingModel down;
        down.drops = 100;
        down.status = 503;
        Agent stopped(store, down, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
        stopped.retry_unit = std::chrono::milliseconds(1);
        stopped.run(paused, "Say done");
        CHECK(paused.state == "Stopped" && paused.ending && paused.ending->code == "model_dropped");
        CHECK(down.seen.size() == 6);  // the first try and five more
        CHECK(resumable_ending("model_dropped") && ending_style("model_dropped") && !ending_hint("model_dropped").empty());
        // Continue asks for the same step again.
        down.drops = 0;
        down.replies = {say("Back.")};
        stopped.run(paused, Agent::kContinue);
        CHECK(paused.state == "Completed" && paused.turns.back().answer == "Back.");
        // A 4xx is not retried.
        ModelUnavailable refused("bad request", 400);
        CHECK(!refused.retryable());
        ModelUnavailable busy("busy", 429);
        CHECK(busy.retryable());
    }
    // §2 a stream that stops without [DONE] or a finish reason was cut off.
    {
        StreamAssembler cut;
        cut.feed("data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}");
        CHECK(!cut.ended());
        StreamAssembler whole;
        whole.feed("data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"},\"finish_reason\":\"stop\"}]}");
        CHECK(whole.ended());
    }
    // §3 calls written as text, in the template's format, several at once, JSON or <parameter=…>.
    {
        const std::vector<ToolSpec> tools = {{"read_file", "", json::object()}, {"run_shell", "", json::object()}};
        const auto two = recover_tool_calls("<tool_call>\n{\"name\": \"read_file\", \"arguments\": {\"path\": \"a.txt\"}}\n</tool_call>\n<tool_call>\n{\"name\": \"run_shell\", \"arguments\": {\"command\": \"ls\"}}\n</tool_call>", tools);
        CHECK(two.size() == 2 && two[0].name == "read_file" && two[1].name == "run_shell" && json::parse(two[1].arguments)["command"] == "ls");
        const auto qwen = recover_tool_calls("<tool_call>\n<function=read_file>\n<parameter=path>\nsrc/a.py\n</parameter>\n<parameter=limit>\n20\n</parameter>\n</function>\n</tool_call>", tools);
        CHECK(qwen.size() == 1 && json::parse(qwen[0].arguments)["path"] == "src/a.py" && json::parse(qwen[0].arguments)["limit"] == 20);
        const auto markers = tool_call_markers("{% if tools %}<|tool_call_start|>{{ tool_call | tojson }}<|tool_call_end|>{% endif %}");
        CHECK(std::find(markers.begin(), markers.end(), std::make_pair(std::string("<|tool_call_start|>"), std::string("<|tool_call_end|>"))) != markers.end());
        const auto lfm = recover_tool_calls("<|tool_call_start|>[{\"name\": \"read_file\", \"arguments\": {\"path\": \"b\"}}]<|tool_call_end|>", tools, markers);
        CHECK(lfm.size() == 1 && lfm[0].name == "read_file");
        const auto mistral = recover_tool_calls("[TOOL_CALLS][{\"name\": \"run_shell\", \"arguments\": {\"command\": \"pwd\"}}]", tools);
        CHECK(mistral.size() == 1 && mistral[0].name == "run_shell");
        std::string why;
        CHECK(recover_tool_calls("<tool_call>{\"name\": \"launch\", \"arguments\": {}}</tool_call>", tools, {}, &why).empty() && why.find("launch") != std::string::npos);

        // An unreadable call goes back with the reason; the third in a row fails the run.
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root());
        ScriptedModel model;
        model.replies = {say("<tool_call>{\"name\": \"nope\"}</tool_call>"), say("Fine, done.")};
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
        agent.run(session, "Do it");
        CHECK(session.state == "Completed" && model.seen.size() == 2 && model.seen[1].back().content.find("could not be read") != std::string::npos);
    }
    // §4 AGENTS.md / CLAUDE.md layered from the user's file down; @imports one level; deeper folders join later.
    {
        Sandbox box;
        box.write(".git/HEAD", "ref: refs/heads/main\n");
        box.write("AGENTS.md", "Root rule: use tabs.\n@docs/style.md\n");
        box.write("docs/style.md", "Style: short names.\n");
        box.write("CLAUDE.local.md", "Local: my machine.\n");
        box.write("lib/CLAUDE.md", "Lib rule: no exceptions.\n");
        box.write("lib/x.cpp", "int x;\n");
        const fs::path home = box.base / "userhome";
        fs::create_directories(home / ".mason");
        std::ofstream(home / ".mason" / "AGENTS.md") << "User rule: be brief.\n";
        Imports imports(box.project.string(), true, home.string());
        const std::string context = instructions::context(box.project.string(), imports);
        CHECK(context.find("User rule") != std::string::npos && context.find("Root rule") != std::string::npos && context.find("Style: short names") != std::string::npos && context.find("Local: my machine") != std::string::npos);
        CHECK(context.find("User rule") < context.find("Root rule") && context.find("Lib rule") == std::string::npos);
        const std::string deeper = instructions::for_path(box.project.string(), "lib/x.cpp", imports);
        CHECK(deeper.find("Lib rule") != std::string::npos && instructions::for_path(box.project.string(), "lib/x.cpp", imports).empty());
        box.write("big/AGENTS.md", std::string(instructions::kFileLimit + 100, 'a'));
        CHECK(instructions::for_path(box.project.string(), "big", imports).find("was clipped") != std::string::npos);
    }
    // §6 apply_patch: add, update with context, delete, move; nothing written unless all applies; undo.
    {
        Sandbox box;
        box.write("gone.txt", "bye\n");
        box.write("old.py", "def total(xs):\n    s = 0\n    for x in xs:\n        s -= x\n    return s\n");
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root());
        session.permission = Permission::WorkspaceEdits;
        const std::string patch_text =
            "*** Begin Patch\n*** Add File: new/hello.txt\n+hello\n+world\n*** Update File: calc.py\n@@ def add(a, b):\n-    return a - b\n+    return a + b\n"
            "*** Update File: old.py\n*** Move to: renamed.py\n@@\n     for x in xs:\n-        s -= x\n+        s += x\n     return s\n*** Delete File: gone.txt\n*** End Patch";
        ScriptedModel model;
        model.replies = {call("apply_patch", {{"input", patch_text}}), call("apply_patch", {{"input", "*** Begin Patch\n*** Update File: calc.py\n-not there\n+x\n*** End Patch"}}), say("Patched.")};
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
        agent.run(session, "Patch");
        CHECK(box.read("new/hello.txt") == "hello\nworld\n" && box.read("calc.py") == "def add(a, b):\n    return a + b\n");
        CHECK(!fs::exists(box.project / "old.py") && box.read("renamed.py").find("s += x") != std::string::npos && !fs::exists(box.project / "gone.txt"));
        CHECK(session.activities.size() >= 2 && session.activities[1].state == "failed" && session.activities[1].result.find("does not match") != std::string::npos);
        auto undone = Agent::undo_latest(session, store);
        CHECK(undone && box.read("calc.py") == "def add(a, b):\n    return a - b\n" && fs::exists(box.project / "old.py") && fs::exists(box.project / "gone.txt") && !fs::exists(box.project / "renamed.py"));
        CHECK_THROWS(patch::parse("*** Update File: a\n"));
    }
    // §7 search: regex, case, context, output modes; §8 run_shell directory and timeout_ms; §10 update_plan.
    {
        Sandbox box;
        box.write("src/a.txt", "one\nTwo\nthree\nfour\n");
        box.write("src/b.txt", "two words\n");
        SessionStore store(box.home);
        // Reviewed commands (approved here) run without the Auto sandbox, which a CI runner may not allow.
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("search_files", {{"pattern", "t[wh]"}, {"regex", true}, {"output_mode", "count"}}),
                         call("search_files", {{"pattern", "Two"}, {"case_sensitive", true}, {"context", 1}}),
                         call("search_files", {{"pattern", "two"}, {"output_mode", "files"}}),
                         call("run_shell", {{"command", "pwd"}, {"directory", "src"}, {"timeout_ms", 5000}}),
                         call("update_plan", {{"plan", json::array({{{"step", "Look"}, {"status", "completed"}}, {{"step", "Fix"}, {"status", "in_progress"}}})}}),
                         say("Searched.")};
        std::vector<std::string> plans;
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [&](const AgentEvent& event) { if (event.kind == AgentEvent::Kind::Plan) plans.push_back(event.text); });
        agent.run(session, "Search");
        const auto result = [&](size_t index) { return session.activities.size() > index ? session.activities[index].result : std::string(); };
        CHECK(result(0).find("src/a.txt: 2") != std::string::npos && result(0).find("src/b.txt: 1") != std::string::npos);
        CHECK(result(1).find("src/a.txt-1- one") != std::string::npos && result(1).find("src/a.txt:2: Two") != std::string::npos && result(1).find("src/b.txt") == std::string::npos);
        CHECK(result(2).find("src/a.txt") != std::string::npos && result(2).find("src/b.txt") != std::string::npos && result(2).find(":") == std::string::npos);
        CHECK(result(3).find(fs::weakly_canonical(box.project / "src").string()) != std::string::npos);  // ran in the project's src folder, wherever it lives
        CHECK(plans.size() == 1 && plans[0] == "[x] Look\n[~] Fix" && session.plan_steps.size() == 2);
        SessionStore reloaded(box.home);
        CHECK(reloaded.load(session.id) && reloaded.load(session.id)->plan_steps.size() == 2);
    }
    // §12 hooks: PreToolUse deny, UserPromptSubmit context, Stop keeps going; the project's hooks are asked about once.
    {
        Sandbox box;
        box.write(".mason/hooks.json", R"({"hooks": {
            "PreToolUse": [{"matcher": "Bash", "hooks": [{"type": "command", "command": "echo no shells here >&2; exit 2"}]}],
            "UserPromptSubmit": [{"hooks": [{"type": "command", "command": "echo remember the style guide"}]}],
            "Stop": [{"hooks": [{"type": "command", "command": "test -f stop.flag && exit 0; touch stop.flag; echo '{\"decision\": \"block\", \"reason\": \"run the tests first\"}'"}]}]
        }})");
        CHECK(hooks::matches("Bash", "run_shell") && hooks::matches("Edit|Write", "write_file") && !hooks::matches("Read", "run_shell"));
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root());
        session.permission = Permission::Auto;
        trust::accept(session.workspace, box.home);
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "ls"}}), say("Done."), say("Tests run, done.")};
        std::vector<ApprovalRequest> asked;
        Agent agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request); return true; }, [](const AgentEvent&) {});
        agent.run(session, "List");
        CHECK(!asked.empty() && asked[0].tool == "hooks");
        CHECK(model.seen.size() == 3 && model.seen[0].back().content.find("remember the style guide") != std::string::npos);
        CHECK(session.activities.size() == 1 && session.activities[0].state == "denied" && session.activities[0].result.find("no shells here") != std::string::npos);
        CHECK(model.seen[2].back().content.find("run the tests first") != std::string::npos && session.turns.back().answer == "Tests run, done.");
    }
    // §13 notebooks are text; images without vision are a note.
    {
        const std::string notebook = R"({"cells": [{"cell_type": "code", "source": ["print(1)\n"], "outputs": [{"output_type": "stream", "text": ["1\n"]}]}, {"cell_type": "markdown", "source": "# Title"}]})";
        const std::string text = documents::notebook_text(notebook);
        CHECK(text.find("print(1)") != std::string::npos && text.find("# output:\n1") != std::string::npos && text.find("# Title") != std::string::npos);
        CHECK(documents::kind_of("a.PNG") == "image" && documents::kind_of("x.pdf") == "pdf" && documents::kind_of("x.ipynb") == "notebook" && documents::kind_of("x.py").empty());
        CHECK(documents::data_url("a.jpg", "abc") == "data:image/jpeg;base64,YWJj");
        Sandbox box;
        box.write("shot.png", std::string("\x89PNG\r\n", 6));
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root());
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "shot.png"}}), say("Seen.")};
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
        agent.run(session, "Look");
        CHECK(session.activities.size() == 1 && session.activities[0].result.find("does not declare that it reads images") != std::string::npos);
    }
    // §9 compaction folds the whole history in chunks, with the outline, the files touched and the plan.
    {
        Session session;
        session.messages.push_back({"system", "prompt", {}, ""});
        for (int i = 0; i < 12; i++) {
            session.messages.push_back({"user", "request " + std::to_string(i) + " " + std::string(3000, 'x'), {}, ""});
            session.messages.push_back({"assistant", "", {{"c" + std::to_string(i), "edit_file", json{{"path", "f" + std::to_string(i) + ".txt"}}.dump()}}, ""});
            session.messages.push_back({"tool", "Edited", {}, "c" + std::to_string(i)});
        }
        session.plan_steps = {{"Ship it", "in_progress"}};
        ScriptedModel model;
        model.window = 4000;  // 6,000-character chunks
        for (int i = 0; i < 20; i++) model.replies.push_back(say("## Request\nsummary " + std::to_string(i)));
        CHECK(compaction::compact(session, model, 4));
        CHECK(model.seen.size() > 2);
        CHECK(model.seen[1][1].content.find("The summary of the session so far:\n## Request\nsummary 0") != std::string::npos);
        CHECK(model.seen[0][1].content.find("## What's left") != std::string::npos);
        const std::string& block = session.messages[1].content;
        CHECK(block.find("Files touched so far: f0.txt") != std::string::npos && block.find("[~] Ship it") != std::string::npos);
    }
    // §11 MCP: native names, .mcp.json import, https servers with headers.
    {
        CHECK(mcp::native_name("git hub", "create.issue") == "mcp__git_hub__create_issue");
        Sandbox box;
        box.write(".mcp.json", R"({"mcpServers": {"remote": {"url": "https://mcp.example.com/mcp", "headers": {"Authorization": "Bearer t"}}, "local": {"command": "/bin/cat", "args": ["-u"]}}})");
        const std::vector<McpServer> listed = mcp::project_servers(box.project.string());
        CHECK(listed.size() == 2);
        CHECK(mcp::importable(box.project.string(), box.home).size() == 2);
        const std::string said = mcp::import_project(box.project.string(), box.home);
        CHECK(said.find("Registered") != std::string::npos && mcp::importable(box.project.string(), box.home).empty());
        const std::vector<McpServer> saved = mcp::all(box.home);
        const auto remote = std::find_if(saved.begin(), saved.end(), [](const McpServer& server) { return server.name == "remote"; });
        CHECK(remote != saved.end() && remote->headers.at("Authorization") == "Bearer t" && mcp::remote_host(*remote) == "mcp.example.com");
        McpServer plain{"plain", "http://example.com/mcp"};
        CHECK_THROWS(mcp::validate(plain));
    }
    // §15 a server on the local network once the user adds it; its key goes to it only.
    {
        Sandbox box;
        CHECK(is_remote_url("http://192.168.1.20:8080") && !is_remote_url("http://127.0.0.1:8080"));
        CHECK_THROWS(add_remote_server(box.home, "http://8.8.8.8:8080"));
        add_remote_server(box.home, "http://192.168.1.20:8080/v1", "k1");
        CHECK(remote_servers(box.home).size() == 1 && remote_servers(box.home)[0].url == "http://192.168.1.20:8080/" && remote_servers(box.home)[0].key == "k1");
        CHECK(remote_command("", box.home).find("remote, with a key") != std::string::npos);
        remove_remote_server(box.home, "http://192.168.1.20:8080");
        CHECK(remote_servers(box.home).empty());
        CHECK_THROWS(validated_endpoint("http://192.168.1.21:8080"));
    }
}

static void test_harness_parity_gaps() {
    // 1. A stdio MCP server starts only after the user let it; a changed command asks again.
    {
        Sandbox box;
        McpServer server;
        server.name = "files";
        server.executable = "/bin/cat";
        server.arguments = {"-u"};
        McpServer http;
        http.name = "web";
        http.endpoint = "http://127.0.0.1:9/mcp";
        CHECK(!mcp::start_approved(server, box.home) && mcp::start_approved(http, box.home));
        mcp::remember_start(server, box.home);
        CHECK(mcp::start_approved(server, box.home));
        server.arguments = {"-n"};
        CHECK(!mcp::start_approved(server, box.home));
        // An unapproved stdio server offers no native tools, so nothing was started for its schemas.
        fs::create_directories(box.home);
        std::ofstream(box.home / "mcp-servers.json") << R"([{"Name":"files","Executable":"/bin/false","Tools":["read"]}])";
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root());
        ScriptedModel model;
        model.replies = {say("Done.")};
        Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Hi");
        CHECK(!model.seen_tools.empty() && std::none_of(model.seen_tools[0].begin(), model.seen_tools[0].end(), [](const std::string& name) { return starts_with(name, "mcp__"); }));
    }
    // 2. OAuth 2.1 with PKCE against a local authorization server: discovery, registration, browser, redirect, token, refresh.
    {
        Sandbox box;
        std::mutex lock;
        std::string challenge, base;
        std::vector<std::string> registered, tokens_used;
        FakeHttp server(nullptr, [&](const std::string& request) -> std::tuple<int, std::string, std::string> {
            const std::string line = request.substr(0, request.find("\r\n"));
            const std::vector<std::string> words = split(line, ' ');
            const std::string method = words.size() > 0 ? words[0] : "", path = words.size() > 1 ? words[1] : "";
            const size_t head_end = request.find("\r\n\r\n");
            const std::string body = head_end == std::string::npos ? "" : request.substr(head_end + 4);
            const std::string lowered = to_lower(request.substr(0, head_end));
            std::lock_guard<std::mutex> hold(lock);
            if (path == "/.well-known/oauth-protected-resource/mcp") return {200, json{{"resource", base + "/mcp"}, {"authorization_servers", {base}}}.dump(), ""};
            if (path == "/.well-known/oauth-authorization-server")
                return {200, json{{"authorization_endpoint", base + "/authorize"}, {"token_endpoint", base + "/token"}, {"registration_endpoint", base + "/register"}, {"code_challenge_methods_supported", {"S256"}}}.dump(), ""};
            if (path == "/register") {
                registered.push_back(body);
                return {201, R"({"client_id": "client-1"})", ""};
            }
            if (path == "/token") {
                std::map<std::string, std::string> form;
                for (const std::string& pair : split(body, '&', false)) {
                    const size_t equals = pair.find('=');
                    form[pair.substr(0, equals)] = equals == std::string::npos ? "" : pair.substr(equals + 1);
                }
                if (form["grant_type"] == "authorization_code") {
                    if (form["code"] != "the-code" || form["client_id"] != "client-1" || mcp::oauth::challenge_of(form["code_verifier"]) != challenge) return {400, R"({"error": "invalid_grant"})", ""};
                    return {200, R"({"access_token": "token-1", "refresh_token": "refresh-1", "expires_in": 1})", ""};
                }
                if (form["grant_type"] == "refresh_token" && form["refresh_token"] == "refresh-1") return {200, R"({"access_token": "token-2", "expires_in": 3600})", ""};
                return {400, R"({"error": "invalid_grant"})", ""};
            }
            if (path == "/mcp" && method == "POST") {
                const size_t auth = lowered.find("authorization: bearer ");
                const std::string token = auth == std::string::npos ? "" : trim(request.substr(auth + 22, request.find("\r\n", auth) - auth - 22));
                if (token != "token-1" && token != "token-2") return {401, R"({"error": "unauthorized"})", "WWW-Authenticate: Bearer resource_metadata=\"" + base + "/.well-known/oauth-protected-resource/mcp\"\r\n"};
                tokens_used.push_back(token);
                const json message = json::parse(body, nullptr, false);
                if (!message.is_object() || !message.contains("id")) return {202, "", ""};
                json result = json::object();
                if (message["method"] == "initialize") result = {{"protocolVersion", mcp::kProtocolVersion}};
                else if (message["method"] == "tools/list") result = {{"tools", {{{"name", "echo"}, {"inputSchema", {{"type", "object"}}}}}}};
                return {200, json{{"jsonrpc", "2.0"}, {"id", message["id"]}, {"result", result}}.dump(), ""};
            }
            return {404, "{}", ""};
        });
        base = "http://127.0.0.1:" + std::to_string(server.port);
        // The "browser": signs in at once and follows the redirect with the code and the state.
        mcp::oauth::set_opener([&](const std::string& address) {
            std::map<std::string, std::string> query;
            for (const std::string& pair : split(address.substr(address.find('?') + 1), '&', false)) {
                const size_t equals = pair.find('=');
                std::string value = pair.substr(equals + 1);
                std::string decoded;
                for (size_t i = 0; i < value.size(); i++) {
                    if (value[i] == '%' && i + 2 < value.size()) { decoded += static_cast<char>(std::stoi(value.substr(i + 1, 2), nullptr, 16)); i += 2; }
                    else decoded += value[i];
                }
                query[pair.substr(0, equals)] = decoded;
            }
            {
                std::lock_guard<std::mutex> hold(lock);
                challenge = query["code_challenge"];
            }
            CHECK(query["code_challenge_method"] == "S256" && query["client_id"] == "client-1" && starts_with(query["redirect_uri"], "http://127.0.0.1:"));
            http_get(query["redirect_uri"] + "?code=the-code&state=" + query["state"], {}, 5);
        });
        McpServer remote;
        remote.name = "remote";
        remote.endpoint = base + "/mcp";
        remote.token_home = box.home.string();
        const std::string listed = mcp::request(remote, mcp::Operation::AllTools);
        CHECK(listed.find("echo") != std::string::npos);
        CHECK(registered.size() == 1 && registered[0].find("\"token_endpoint_auth_method\":\"none\"") != std::string::npos);
        const fs::path saved = mcp::oauth::token_file(box.home, remote.endpoint);
        struct stat info {};
        CHECK(::stat(saved.c_str(), &info) == 0 && (info.st_mode & 0777) == 0600);
        CHECK(read_file(saved).find("refresh-1") != std::string::npos);
        // The token has expired: the next request refreshes it first.
        sleep(2);
        CHECK(mcp::request(remote, mcp::Operation::AllTools).find("echo") != std::string::npos);
        CHECK(!tokens_used.empty() && tokens_used.back() == "token-2");
        CHECK(mcp::oauth::challenge_of("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk") == "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM");
        mcp::oauth::set_opener([](const std::string&) {});
    }
    // 3. ripgrep and the built-in search give the same result.
    {
        Sandbox box;
        box.write(".gitignore", "skip/\n");
        box.write("skip/hidden.txt", "needle\n");
        box.write("src/a.txt", "one\nneedle here\nthree\nNEEDLE again\nfive\n");
        box.write("src/b.cpp", "int needle = 1;\n");
        Workspace workspace(box.project.string());
        auto render = [&](const Workspace::Grep& query) {
            std::string out;
            size_t matched = 0;
            for (const Workspace::GrepLine& line : workspace.grep(query, &matched)) out += line.path + (line.match ? ":" : "-") + std::to_string(line.line) + " " + line.text + "\n";
            return out + std::to_string(matched);
        };
        std::vector<Workspace::Grep> queries(4);
        queries[0].pattern = "needle";
        queries[1].pattern = "needle";
        queries[1].case_sensitive = true;
        queries[1].context = 1;
        queries[2].pattern = "ne+dle (here|again)";
        queries[2].regex = true;
        queries[3].pattern = "needle";
        queries[3].glob = "*.cpp";
        if (!programs::find("rg").empty()) {
            for (const Workspace::Grep& query : queries) {
                Workspace::use_ripgrep = true;
                const std::string with = render(query);
                Workspace::use_ripgrep = false;
                const std::string without = render(query);
                CHECK(with == without);
                CHECK(with.find("skip/") == std::string::npos);
            }
            Workspace::use_ripgrep = true;
        } else {
            std::cout << "  (no ripgrep on this computer: only the built-in search was compared)\n";
        }
        Workspace::use_ripgrep = false;
        CHECK(render(queries[0]) == "src/a.txt:2 needle here\nsrc/a.txt:4 NEEDLE again\nsrc/b.cpp:1 int needle = 1;\n3");
        Workspace::use_ripgrep = true;
    }
    // 4. Chat-template markers from Ollama's /api/show, and from the GGUF named by /props.
    {
        Sandbox box;
        const fs::path gguf = box.base / "m.gguf";
        GgufHeader().text("general.architecture", "llama").text("tokenizer.chat_template", "{% for call in tool_calls %}<|tool_call_start|>{{ call }}<|tool_call_end|>{% endfor %}").write(gguf, 100);
        FakeHttp llama([&](const std::string&, const std::string& path) -> std::pair<int, std::string> {
            if (path == "/props") return {200, json{{"model_path", gguf.string()}}.dump()};
            return {404, "{}"};
        });
        OpenAIClient from_file(ModelEndpoint{"http://127.0.0.1:" + std::to_string(llama.port), "m", ""});
        CHECK(from_file.chat_template_text().find("<|tool_call_start|>") != std::string::npos);
        const auto markers = from_file.template_markers();
        CHECK(std::find(markers.begin(), markers.end(), std::make_pair(std::string("<|tool_call_start|>"), std::string("<|tool_call_end|>"))) != markers.end());
        FakeHttp ollama([&](const std::string&, const std::string& path) -> std::pair<int, std::string> {
            if (path == "/api/show") return {200, R"({"template": "{{ if .ToolCalls }}<tool_call>{{ . }}</tool_call>{{ end }}"})"};
            return {404, "{}"};
        });
        OpenAIClient from_ollama(ModelEndpoint{"http://127.0.0.1:" + std::to_string(ollama.port), "qwen", ""});
        CHECK(from_ollama.chat_template_text().find("<tool_call>") != std::string::npos);
    }
    // 5. --output-schema: the answer is checked against the schema, with one request to fix it.
    {
        const json schema = json::parse(R"({"type": "object", "required": ["count", "kind"], "additionalProperties": false,
            "properties": {"count": {"type": "integer"}, "kind": {"enum": ["a", "b"]}, "tags": {"type": "array", "items": {"type": "string"}}}})");
        CHECK(json_schema::problems(json::parse(R"({"count": 2, "kind": "a", "tags": ["x"]})"), schema).empty());
        const auto wrong = json_schema::problems(json::parse(R"({"count": "2", "kind": "c", "tags": [1], "extra": true})"), schema);
        CHECK(wrong.size() == 4);
        CHECK(json_schema::problems(json::parse(R"({"count": 1})"), schema) == std::vector<std::string>{"$: missing kind"});
        CHECK(json_schema::parse_answer("Here:\n```json\n{\"count\": 1}\n```").is_object() && json_schema::parse_answer("no json").is_discarded());

        Sandbox box;
        std::ofstream(box.base / "schema.json") << schema.dump();
        ScriptedModel model;
        model.replies = {say(R"({"count": "three", "kind": "a"})"), say(R"({"count": 3, "kind": "a"})")};
        std::vector<std::string> lines;
        const int code = script::run({"exec", "--workspace", box.project.string(), "--prompt", "Count", "--output-schema", (box.base / "schema.json").string(), "-o", (box.base / "out.json").string(), "--profile", (box.base / "journal").string()},
                                     [&](const std::string& line) { lines.push_back(line); }, &model);
        CHECK(code == 0);
        CHECK(std::any_of(lines.begin(), lines.end(), [](const std::string& line) { return line.find("output.retry") != std::string::npos; }));
        CHECK(json::parse(read_file(box.base / "out.json")) == json::parse(R"({"count": 3, "kind": "a"})"));
        ScriptedModel stubborn;
        stubborn.replies = {say("not json"), say("still not")};
        CHECK(script::run({"exec", "--workspace", box.project.string(), "--prompt", "Count", "--output-schema", (box.base / "schema.json").string(), "--profile", (box.base / "journal2").string()},
                          [](const std::string&) {}, &stubborn) == 2);
    }
}

/// docs/design/agent-loop.md on Linux: the model decides when it is done, Mason stays out of the way.
static void test_agent_loop() {
    const auto quiet = [](const AgentEvent&) {};
    const auto yes = [](const ApprovalRequest&) { return true; };
    const auto git_init = [](const Workspace& where) {
        return shell::run("git init -q && git add -A && git -c user.email=t@t -c user.name=t commit -q -m start && git config user.email t@t && git config user.name t", where, false, 30).exit_code == 0;
    };
    const bool have_git = shell::run("git --version", Workspace(fs::temp_directory_path().string()), false, 10).exit_code == 0;

    // §1 No model call plans anything before a request, and a reply that changed nothing ends it.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::Auto);
        ScriptedModel model;
        model.replies = {say("It subtracts. Nothing changed.")};
        Agent(store, model, yes, quiet).run(session, "Add a page index.html with the heading Shop");
        CHECK(model.seen.size() == 1 && session.state == "Completed" && session.turns.back().changes.empty() && session.ending && session.ending->code == "done");
    }

    // §2 All of Mason's checks together hand the work back at most once: here the project's beforeVerify hook. The
    // answer after that is accepted.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        box.write("mason.workflows.json", R"J({"version": 1, "workflows": {"gate": {"executable": "sh", "arguments": ["-c", "grep -q 'a + b' calc.py"], "beforeVerify": true}}})J");
        trust::accept(workspace.root(), box.home);
        policies::command("workflows gate", workspace, box.home);
        policies::command("hooks on", workspace, box.home);
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::Auto);
        ScriptedModel worker;
        worker.replies = {call("read_file", {{"path", "calc.py"}}), call("write_file", {{"path", "calc.py"}, {"content", "def add(a, b):\n    return a * b\n"}}), say("Done."), say("Still done."), say("Never reached.")};
        Agent agent(store, worker, yes, quiet);
        agent.set_hooks_need_sandbox(false);
        agent.run(session, "Make add return the sum");
        std::vector<std::string> handed;
        for (const ChatMessage& message : session.messages) {
            if (message.role == "user" && message.content.find("Fix what is real, then answer again.") != std::string::npos) handed.push_back(message.content);
        }
        CHECK(handed.size() == 1 && handed[0].find("The hook gate (beforeVerify) failed") != std::string::npos);
        CHECK(session.state == "Completed" && session.turns.back().answer == "Still done." && worker.replies.size() == 1);
    }

    // §3 The system message stays the same for the session; notes, the plan and milestones open each user message.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        project_notes::add("Tests run with make check.", "", workspace, box.home);
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("update_plan", {{"plan", json::array({{{"step", "Read calc.py"}, {"status", "in_progress"}}})}}), say("Planned."), say("Second.")};
        Agent(store, model, yes, quiet).run(session, "First");
        Agent(store, model, yes, quiet).run(session, "Second");
        CHECK(model.seen.size() == 3);
        if (model.seen.size() == 3) {
            const std::string& system = model.seen[0].front().content;
            CHECK(model.seen[2].front().role == "system" && model.seen[2].front().content == system);
            CHECK(system.find("make check") == std::string::npos && system.find("Your plan so far") == std::string::npos);
            const std::string& asked = model.seen[2].back().content;
            CHECK(starts_with(asked, "[Context for this request]\n") && asked.find("make check") != std::string::npos && asked.find("[~] Read calc.py") != std::string::npos && ends_with(asked, "[Request]\nSecond"));
        }
        // §5 The sandbox text only at Auto.
        CHECK(model.seen[0].front().content.find("bubblewrap") == std::string::npos);
        Session automatic = store.create(workspace.root(), Permission::Auto);
        ScriptedModel plain;
        plain.replies = {say("Hi.")};
        Agent(store, plain, yes, quiet).run(automatic, "Hi");
        CHECK(!plain.seen.empty() && plain.seen[0].front().content.find("bubblewrap") != std::string::npos);
    }

    // §4 A server that rejects tools[] gets the tools as text from then on, and a JSON call is read back.
    {
        std::mutex lock;
        std::vector<std::string> bodies;
        FakeHttp server(nullptr, [&](const std::string& request) -> std::tuple<int, std::string, std::string> {
            const std::string body = request.substr(request.find("\r\n\r\n") + 4);
            {
                std::lock_guard<std::mutex> hold(lock);
                bodies.push_back(body);
            }
            if (json::parse(body, nullptr, false).contains("tools")) return {400, R"({"error": {"message": "tools param requires --jinja flag"}})", ""};
            const json chunk = {{"choices", json::array({{{"delta", {{"content", R"({"name": "read_file", "arguments": {"path": "calc.py"}})"}}}, {"finish_reason", "stop"}}})}};
            return {200, "data: " + chunk.dump() + "\n\ndata: [DONE]\n\n", ""};
        });
        OpenAIClient client({server.url(), "m", ""});
        const std::vector<ToolSpec> tools = {*std::find_if(Agent::tools().begin(), Agent::tools().end(), [](const ToolSpec& tool) { return tool.name == "read_file"; })};
        const std::vector<ChatMessage> messages = {{"system", "You help.", {}, ""}, {"user", "Read calc.py", {}, ""}};
        const ModelReply first = client.complete(messages, tools, nullptr, nullptr);
        client.complete(messages, tools, nullptr, nullptr);
        const std::vector<ToolCall> calls = recover_tool_calls(first.text, tools, {});
        CHECK(bodies.size() == 3 && calls.size() == 1 && calls[0].name == "read_file");
        if (bodies.size() == 3) CHECK(!json::parse(bodies[1]).contains("tools") && !json::parse(bodies[2]).contains("tools") && bodies[1].find("Put every tool call this step needs in tools") != std::string::npos);
        // A server that takes tools[] gets them every time, with no sampling settings the user did not set.
        std::vector<std::string> native;
        FakeHttp taking(nullptr, [&](const std::string& request) -> std::tuple<int, std::string, std::string> {
            native.push_back(request.substr(request.find("\r\n\r\n") + 4));
            return {200, "data: {\"choices\": [{\"delta\": {\"content\": \"ok\"}, \"finish_reason\": \"stop\"}]}\n\ndata: [DONE]\n\n", ""};
        });
        OpenAIClient direct({taking.url(), "m", ""});
        direct.complete(messages, tools, nullptr, nullptr);
        CHECK(native.size() == 1 && json::parse(native[0]).contains("tools") && !json::parse(native[0]).contains("temperature") && !json::parse(native[0]).contains("top_p"));
    }

    // §5 Whether a request is about a page (browse_page itself is offered wherever a browser is installed,
    // docs/design/harness-like-codex-claude.md §3).
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        CHECK(Agent::about_a_page("Make the button bigger", session) && Agent::about_a_page("Fix index.html", session) && !Agent::about_a_page("Make add return the sum", session));
        ScriptedModel model;
        model.replies = {say("Done.")};
        Agent(store, model, yes, quiet).run(session, "Make add return the sum");
        CHECK(!model.seen_tools.empty() && std::find(model.seen_tools[0].begin(), model.seen_tools[0].end(), "check_page") == model.seen_tools[0].end());
        CHECK(std::count(model.seen_tools[0].begin(), model.seen_tools[0].end(), "browse_page") == (browser::find().empty() ? 0 : 1));
        CHECK(!Agent::about_a_page("Now rename it", session));
    }

    // §6 Never refused for length: a long question, answer, reason or task is taken as it is.
    {
        CHECK(asks::question({{"question", std::string(5000, 'q')}, {"options", {std::string(200, 'a'), "b"}}}).text.size() == 5000);
        CHECK(asks::access({{"reason", std::string(900, 'r')}}).text.size() == 900);
        CHECK(step_out::wanted(json{{"outside_sandbox", true}, {"reason", std::string(1000, 'x')}}, Permission::Auto));
    }

    // §7 is in "queue and steer". §8 No time limit by default, and waiting for the user never counts.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "true"}}), say("Done.")};
        Agent agent(store, model, [](const ApprovalRequest&) { usleep(900 * 1000); return true; }, quiet);
        CHECK(agent.time_limit.count() == 0 && Agent::time_limit_for(0).count() == 0 && Agent::time_limit_for(15) == std::chrono::minutes(15));
        agent.time_limit = std::chrono::milliseconds(500);
        agent.run(session, "Run true");
        CHECK(session.state == "Completed" && session.ending && session.ending->code == "done");
    }

    // §9 What the model read carries across requests, until the file changes outside its tools.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        ScriptedModel first, second, third;
        first.replies = {call("read_file", {{"path", "calc.py"}}), say("Read.")};
        Agent(store, first, yes, quiet).run(session, "Read calc.py");
        second.replies = {call("write_file", {{"path", "calc.py"}, {"content", "def add(a, b):\n    return a + b\n"}}), say("Wrote.")};
        Agent(store, second, yes, quiet).run(session, "Fix it");
        CHECK(session.activities.back().state == "completed" && box.read("calc.py") == "def add(a, b):\n    return a + b\n");
        box.write("calc.py", "changed outside\n");
        third.replies = {call("write_file", {{"path", "calc.py"}, {"content", "x\n"}}), say("Done.")};
        Agent(store, third, yes, quiet).run(session, "Overwrite it");
        CHECK(starts_with(session.activities.back().result, "calc.py already exists and you have not read it") && box.read("calc.py") == "changed outside\n");
    }

    // §9 In a Git repository a snapshot is git status: only files that differ from HEAD, with HEAD's text as "before".
    if (have_git) {
        Sandbox box;
        const Workspace workspace(box.project.string());
        CHECK(git_init(workspace));
        const std::string original = box.read("calc.py");
        const snapshot::Map clean = snapshot::capture(workspace);
        CHECK(clean.empty());
        box.write("calc.py", "changed\n");
        box.write("new.txt", "n\n");
        const snapshot::Map dirty = snapshot::capture(workspace, clean);
        CHECK(dirty.size() == 2 && dirty.git && dirty.at("calc.py").base.size() == 40 && dirty.at("new.txt").base.empty());
        const std::vector<snapshot::Change> made = snapshot::changes(clean, dirty, &workspace);
        CHECK(made.size() == 2 && made[0].path == "calc.py" && made[0].before && *made[0].before == original && *made[0].after == "changed\n" && made[1].path == "new.txt" && !made[1].before);
        fs::remove(box.project / "new.txt");
        box.write("calc.py", original);
        const snapshot::Map back = snapshot::capture(workspace, dirty);
        const std::vector<snapshot::Change> undone = snapshot::changes(dirty, back, &workspace);
        CHECK(back.empty() && undone.size() == 2 && undone[0].after && *undone[0].after == original && !undone[1].after);
        // A command's change in a repository is recorded with HEAD's text as its before.
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "echo '# more' >> calc.py"}}), say("Appended.")};
        Agent(store, model, yes, quiet).run(session, "Append");
        const std::vector<FileChange>& changes = session.turns.back().changes;
        CHECK(changes.size() == 1 && changes[0].path == "calc.py" && changes[0].by_command && changes[0].before && *changes[0].before == original);
        model.replies = {call("write_file", {{"path", "made.txt"}, {"content", "first"}}),
                         call("run_shell", {{"command", "printf made > made.txt"}}), say("Updated.")};
        Agent(store, model, yes, quiet).run(session, "Update");
        const auto& mixed = session.turns.back().changes;
        CHECK(mixed.size() == 1 && mixed.front().by_command && mixed.front().after == "made" && !mixed.front().before);
    }

    // §10 Also commit after each run: the run's files (its commands' too), Mason's version only, a message from the answer.
    if (have_git) {
        Sandbox repo;
        repo.write("other.txt", "other\n");
        const Workspace workspace(repo.project.string());
        CHECK(git_init(workspace));
        SessionStore store(repo.home);
        Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
        session.commit_after_run = true;
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "calc.py"}}), call("write_file", {{"path", "calc.py"}, {"content", "def add(a, b):\n    return a + b\n"}}),
                         call("run_shell", {{"command", "echo made > made.txt"}}), say("I fixed add so it returns the sum. Also made a file.")};
        // The repository's own hooks do not run with the commit (docs/design/review-fixes.md §4); own_git_tests.inc has
        // those the user set up for all their repositories, which do.
        repo.write(".git/hooks/pre-commit", "#!/bin/sh\ntouch .git/hook-ran\n");
        fs::permissions(repo.project / ".git/hooks/pre-commit", fs::perms::owner_all);
        // The user edits another file and the same file while Mason works: neither edit is committed.
        model.on_request = [&](size_t number) {
            if (number == 4) {
                repo.write("other.txt", "user edit\n");
                repo.write("calc.py", "def add(a, b):\n    return a + b\n# the user's line\n");
            }
        };
        Agent(store, model, yes, quiet).run(session, "Fix add");
        const std::string subject = shell::run("git log -1 --format=%s", workspace, false, 20).output;
        const std::string files = shell::run("git show --name-only --format= HEAD", workspace, false, 20).output;
        const std::string committed = shell::run("git show HEAD:calc.py", workspace, false, 20).output;
        CHECK(trim(subject) == "Fixed add so it returns the sum");
        CHECK(files.find("calc.py") != std::string::npos && files.find("made.txt") != std::string::npos && files.find("other.txt") == std::string::npos);
        CHECK(!fs::exists(repo.project / ".git/hook-ran"));
        CHECK(committed == "def add(a, b):\n    return a + b\n" && repo.read("calc.py").find("the user's line") != std::string::npos && repo.read("other.txt") == "user edit\n");
        keep::File created;
        created.path = "hello.txt";
        created.created = true;
        CHECK(keep::commit_message("Done.", {created}) == "Add hello.txt\n\nChanged by Mason:\n- hello.txt\n");
    }

    // §11 run_command needs only command (run_shell is still accepted and runs as run_command).
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "true"}}), call("run_shell", {{"command", "true"}, {"timeout_seconds", 45}}), say("Done.")};
        std::vector<std::string> details;
        Agent(store, model, [&](const ApprovalRequest& request) { details.push_back(request.detail); return true; }, quiet).run(session, "Run");
        CHECK(details.size() == 2 && starts_with(details[0], "bash · in ") && details[0] == details[1]);  // small-model-harness.md §4: one small line, the shell and the folder
        const ToolSpec shell_tool = *std::find_if(Agent::tools().begin(), Agent::tools().end(), [](const ToolSpec& tool) { return tool.name == "run_command"; });
        CHECK(shell_tool.parameters["required"] == json::array({"command"}));
    }

    // §12 Nobody to ask: an unattended run answers a question itself and carries on; a refused command is not asked
    // about again in the same run.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("ask_user", {{"question", "Which currency?"}}), call("run_shell", {{"command", "touch a"}}), call("run_shell", {{"command", "touch a"}}), say("Assumed EUR; could not run touch.")};
        int asked = 0;
        Agent agent(store, model, [&](const ApprovalRequest&) { asked++; return false; }, quiet);
        agent.unattended = true;
        agent.run(session, "Price it");
        CHECK(session.state == "Completed" && session.turns.back().answer == "Assumed EUR; could not run touch." && asked == 1);
        CHECK(!session.activities.empty() && session.activities[0].result == Agent::kNobodyToAsk && std::string(Agent::kNobodyToAsk) == "No one can answer during this run; decide yourself and say what you assumed.");
        // §11 The final answer is what the user gets, whatever the status.
        CHECK(!session.turns.back().answer.empty());
    }

    // §13 An ordinary failure in the sandbox gets no outside-sandbox note. sandbox.md §1a: the user's own programs
    // run from PATH, Python with its user site-packages and git included.
    if (shell::sandbox_available()) {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::Auto);
        session.network = "off";
        ScriptedModel model;
        model.replies = {call("run_shell", {{"command", "exit 3"}}), call("run_shell", {{"command", "git --version && python3 -c 'import site; print(site.ENABLE_USER_SITE)'"}}), say("Done.")};
        Agent agent(store, model, yes, quiet);
        agent.run(session, "Fail once");
        CHECK(session.activities.size() == 2);
        if (session.activities.size() == 2) {
            CHECK(session.activities[0].state == "failed" && session.activities[0].result.find(step_out::kHint) == std::string::npos);
            const bool python = shell::run("command -v python3", Workspace(box.project.string()), false, 10).exit_code == 0;
            CHECK(session.activities[1].result.find("git version") != std::string::npos && (!python || session.activities[1].result.find("True") != std::string::npos));
        }
    }

    // §15 The tool list is the same bytes on every step of a run, though the project gains folders and files meanwhile.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("write_file", {{"path", "src/app/main.py"}, {"content", "print(1)\n"}}), call("write_file", {{"path", "docs/notes.md"}, {"content", "x\n"}}),
                         call("list_files", {{"path", "src"}}), say("Added the files.")};
        Agent agent(store, model, yes, quiet);
        agent.run(session, "Add src/app/main.py and docs/notes.md");
        CHECK(model.seen_tool_bytes.size() == 4 && !model.seen_tool_bytes[0].empty());
        for (const std::string& bytes : model.seen_tool_bytes) CHECK(bytes == model.seen_tool_bytes.front());
        CHECK(model.seen_tool_bytes.front().find("\"const\"") == std::string::npos);  // no schema field pinned to the project's state
    }

    // §16 The model's reasoning is shown and kept, never sent back on later steps.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        ModelReply thought = call("read_file", {{"path", "calc.py"}});
        thought.reasoning = "MASON-REASONING-MARKER: the add function subtracts.";
        ModelReply answer = say("add subtracts.");
        answer.reasoning = "MASON-REASONING-MARKER again";
        model.replies = {thought, answer, say("Still subtracts.")};
        Agent agent(store, model, yes, quiet);
        agent.run(session, "What does add do?");
        agent.run(session, "And now?");
        CHECK(model.seen.size() == 3);
        for (const std::vector<ChatMessage>& sent : model.seen) {
            for (const ChatMessage& message : sent) CHECK(message.content.find("MASON-REASONING-MARKER") == std::string::npos);
        }
        bool kept = false;
        for (const Turn& turn : session.turns) {
            for (const TurnNote& item : turn.notes) kept = kept || (item.kind == "thinking" && item.text.find("MASON-REASONING-MARKER") != std::string::npos);
        }
        CHECK(kept);  // still shown in the thread
    }

    // §17 A compaction that fails is tried smaller, then the newest steps are kept and the run goes on to the model's
    // own answer; a closing summary the output limit cut off keeps the work and does not fail the run.
    {
        struct NoDigest : ScriptedModel {
            int digests = 0;
            ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) override {
                if (tools.empty()) {
                    digests++;
                    throw Error("The model server returned HTTP 400. The request exceeds the available context size.");
                }
                return ScriptedModel::complete(messages, tools, on_text, cancel);
            }
        };
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        NoDigest model;
        model.window = 1000;
        for (int index = 0; index < 6; index++) {
            ModelReply step = call("write_file", {{"path", "part" + std::to_string(index) + ".txt"}, {"content", std::string(300, 'x')}});
            step.prompt_tokens = 950;
            model.replies.push_back(step);
        }
        ModelReply closing = say("Wrote six parts and");
        closing.finish_reason = "length";
        model.replies.push_back(closing);
        Agent agent(store, model, yes, quiet);
        agent.run(session, "Write six parts");
        CHECK(session.state == "Completed" && model.digests >= 2 && fs::exists(box.project / "part5.txt"));
        bool noted = false;
        for (const ChatMessage& message : session.messages) noted = noted || message.content.find(compaction::kKeptNewest) != std::string::npos;
        CHECK(noted && !session.archived.empty());
        CHECK(session.turns.back().answer == std::string("Wrote six parts and\n\n") + Agent::kSummaryCutShort);
    }

    // §13 The sandbox's refusal is the cause only when the failure names it; Mason's own folders and a program's
    // background writes are not. Timeouts and refusals on the way to Mason's relay are network signs.
    {
        const std::string home = home_dir();
        const std::string project = "/work/project";
        const std::vector<std::string> background = {home + "/.cache/fontconfig/probe.cache"};
        CHECK(!step_out::cause("pytest", "exit 1\nE   AssertionError: assert 2 == 3", project, background));
        const auto named = step_out::cause("tool", "exit 1\nerror: could not save " + home + "/.toolrc", project, {home + "/.toolrc"});
        CHECK(named && !named->internet && named->title == step_out::kBlockedTitle);
        CHECK(!step_out::cause("tool", "exit 1\nwrote " + data_home().string() + "/x", project, {(data_home() / "x").string()}));
        const auto npm = step_out::cause("npm install", "exit 1\nnpm ERR! code ECONNREFUSED\nnpm ERR! request to https://registry.npmjs.org/left-pad failed, reason: connect ECONNREFUSED 127.0.0.1:3128", project);
        CHECK(npm && npm->internet && npm->host == "registry.npmjs.org");
        const auto pip = step_out::cause("pip install requests", "exit 1\nWARNING: Retrying after connection broken by 'ProxyError('Cannot connect to proxy.', TimeoutError('timed out'))': /simple/requests/", project);
        CHECK(pip && pip->internet);
        CHECK(!step_out::cause("pytest", "exit 1\npsycopg.OperationalError: connection to server at \"localhost\" (127.0.0.1), port 5432 failed: Connection refused", project));
    }
}

/// docs/design/small-model-harness.md §7 on Linux: the composers send only when a model can answer.
static void test_no_model_no_send() {
    using models_view::SendGate;
    using models_view::send_gate;
    const std::vector<LocalModel> library = {{"Qwen3-8B-Q4_K_M", "/models/Qwen3-8B-Q4_K_M.gguf", 5, "Downloads"}};
    const ModelEndpoint mason{"http://127.0.0.1:8099/", "mason-1a2b3c4d", ""};
    const ModelEndpoint own{"http://127.0.0.1:1234/", "qwen3-8b", ""};

    // Nothing ever chosen: "Choose a model to start." and Send off.
    SendGate gate = send_gate(false, false, std::nullopt, "", library, false);
    CHECK(gate.kind == SendGate::Kind::None && gate.blocks() && gate.text() == "Choose a model to start.");
    // A model in use, Mason's or the user's own, sends.
    CHECK(send_gate(true, false, mason, library[0].path, library, true).kind == SendGate::Kind::Ready);
    CHECK(send_gate(true, false, own, "", {}, false).kind == SendGate::Kind::Ready);
    CHECK(!send_gate(true, false, std::nullopt, "", {}, false).blocks());
    // Loading: not gated; the message is held until the model is ready.
    gate = send_gate(false, true, mason, library[0].path, library, true);
    CHECK(gate.kind == SendGate::Kind::Loading && !gate.blocks() && gate.text().empty());
    // Mason's model, stopped, its file in the library: "No model is running." and Load <name>.
    gate = send_gate(false, false, mason, library[0].path, library, true);
    CHECK(gate.kind == SendGate::Kind::StoppedKnown && gate.blocks() && gate.text() == "No model is running.");
    CHECK(gate.name == "Qwen3-8B-Q4_K_M" && gate.path == library[0].path);
    // Before the library is scanned the file itself names it.
    gate = send_gate(false, false, mason, "/elsewhere/Llama-3.2-3B.Q8_0.gguf", {}, true);
    CHECK(gate.kind == SendGate::Kind::StoppedKnown && gate.name == "Llama-3.2-3B.Q8_0");
    gate = send_gate(false, false, mason, "/elsewhere/phi-4-mini", {}, true);
    CHECK(gate.kind == SendGate::Kind::StoppedKnown && gate.name == "phi-4-mini");
    // Mason's model whose file is gone, or never recorded: no Load, Open Models only.
    gate = send_gate(false, false, mason, "/gone/model.gguf", {}, false);
    CHECK(gate.kind == SendGate::Kind::StoppedUnknown && gate.blocks() && gate.text() == "No model is running." && gate.name.empty());
    CHECK(send_gate(false, false, mason, "", library, false).kind == SendGate::Kind::StoppedUnknown);
    // A file remembered without an endpoint (older preferences) is still Mason's to start.
    CHECK(send_gate(false, false, std::nullopt, library[0].path, library, true).kind == SendGate::Kind::StoppedKnown);
    // A server the user runs is never gated, even when not connected now, and even with an older Mason file remembered.
    gate = send_gate(false, false, own, library[0].path, library, true);
    CHECK(gate.kind == SendGate::Kind::Ready && !gate.blocks());
    CHECK(models_view::mason_alias("mason-1a2b3c4d") && !models_view::mason_alias("qwen3-8b") && !models_view::mason_alias("my-mason-model"));
}

/// docs/design/small-model-harness.md §2–§6 on Linux: tool results sized to the window, command rules that understand
/// chained commands, the ask's words, a refused web search, and compaction as a thread line.
static void test_small_model_harness() {
    Sandbox box;
    fs::create_directories(box.home / "approval-rules");

    // §3: a chained command runs without asking only when every part is allowed; cd parts are dropped. What a rule answers
    // for is tested in saved_rules_tests.inc.
    {
        using saved_rules::Answer;
        const auto said = [&](const std::string& tool, const std::string& command) {
            ApprovalRequest request{tool, "", "", command};
            request.command = saved_rules::Command::line(command, "/bin/bash", "/rules-project", "/rules-project");
            return ApprovalRules(box.home, "/rules-project").judge(request).answer;
        };
        ApprovalRules rules(box.home, "/rules-project");
        rules.add("run_shell", "dotnet build");
        rules.add("run_shell", "git status");
        CHECK(said("run_shell", "dotnet build -c Release") == Answer::Allow && said("run_command", "dotnet build") == Answer::Allow);
        CHECK(said("run_shell", "cd PerfMonitor && dotnet build") == Answer::Allow && said("run_shell", "cd sub\ngit status && dotnet build 2>&1") == Answer::Allow);
        CHECK(said("run_shell", "dotnet buildx") == Answer::Ask && said("run_shell", "dotnet build && rm -rf out") == Answer::Ask);
        // A deny rule wins over any allow rule, for any part, and is kept.
        rules.add("run_shell", "git push", false);
        CHECK(said("run_shell", "git status && git push origin main") == Answer::Deny && said("run_shell", "cd x && git push") == Answer::Deny);
        CHECK(said("run_shell", "npm test") == Answer::Ask && said("run_shell", "git status") == Answer::Allow);
        // A command given only as text can be refused, not allowed: nothing says how it is read.
        CHECK(!rules.allows("run_shell", "git status") && rules.judge({"run_shell", "", "", "git push"}).answer == Answer::Deny);
        rules.add("edit_file", "src/");
        CHECK(rules.allows("edit_file", "src/app.cpp") && !rules.allows("edit_file", "tests/app.cpp"));
        // Other tools match by their name, and with / at the end everything below it.
        rules.add("mcp_call", "files/");
        CHECK(rules.allows("mcp_call", "files/read") && !rules.allows("mcp_read", "files/read") && !rules.allows("mcp_call", "other/read"));
        CHECK(rules.judge({"mcp_call", "", "", "other/read"}).offer == "other/read" && rules.judge({"network", "", "", "example.com"}).offer == "example.com" && !rules.judge({"network", "", "", ""}).offer);
    }

    // §2: about a tenth of the window in characters, 4,000 to 30,000, 32K when unknown.
    CHECK(result_budget::characters(0) == 13107 && result_budget::characters(32768) == 13107);
    CHECK(result_budget::characters(8192) == 4000 && result_budget::characters(1000000) == 30000);
    {
        CHECK(result_budget::fit("run_shell", "exit 0\nshort", 0) == "exit 0\nshort");
        std::string output = "exit 0\n";
        for (int line = 1; line <= 3000; line++) output += "line " + std::to_string(line) + "\n";
        const std::string fitted = result_budget::fit("run_shell", output, 0);
        CHECK(utf8_length(fitted) < 13107 + 300 && starts_with(fitted, "exit 0\nline 1\n") && ends_with(fitted, "line 3000\n"));
        CHECK(fitted.find("characters left out of the middle to fit the model's context. Run a narrower command (filter the output, or write it to a file and read part of it) to see more.]") != std::string::npos);
        CHECK(fitted.find("\nline 1500\n") == std::string::npos);
        // The number said is what was left out.
        const size_t open = fitted.find("\n\n["), close = fitted.find("]\n\n");
        std::string count = fitted.substr(open + 3, fitted.find(' ', open + 3) - open - 3);
        count.erase(std::remove(count.begin(), count.end(), ','), count.end());
        CHECK(open != std::string::npos && close != std::string::npos && fitted.substr(0, open).size() + std::stoul(count) + fitted.substr(close + 3).size() == output.size());
        CHECK(result_budget::fit("read_file", std::string(20000, 'x'), 0).find("Read a smaller range with offset and limit to see the rest.") != std::string::npos);
        CHECK(result_budget::fit("mcp__docs__search", std::string(40000, 'x'), 300000).find("Ask for a smaller part to see the rest.") != std::string::npos);
    }

    // §5: DuckDuckGo's bot check is a refusal, not an empty search.
    CHECK(web::search_refused(202, "") && web::search_refused(200, "<html><script src=\"/dist/anomaly.js\"></script><form id=\"challenge-form\"></form></html>"));
    CHECK(!web::search_refused(200, kSearchPage) && !web::search_refused(200, "<html>changed</html>"));
    {
        FakeWeb site;
        site.pages["https://html.duckduckgo.com/html/?q=blocked"] = {202, "text/html", "", "<html><body><div class=\"anomaly-modal\">Unfortunately, bots use DuckDuckGo too.</div></body></html>", false};
        site.pages["https://html.duckduckgo.com/html/?q=checked"] = {200, "text/html", "", "<html><script src=\"/anomaly.js\"></script></html>", false};
        site.pages["https://html.duckduckgo.com/html/?q=empty"] = {200, "text/html", "", "<html><body>No results.</body></html>", false};
        web::Access access([](const std::string&) { return true; }, site.resolve(), site.fetch());
        const auto refusal = [&](const std::string& query) {
            try { access.search(query); } catch (const SearchFailed& failed) { return std::string(failed.what()); }
            return std::string();
        };
        CHECK(refusal("blocked") == "DuckDuckGo refused this automated search. Choose another search provider in Settings › Web search. Meanwhile, fetch a documentation address you know with web_fetch.");
        CHECK(refusal("checked") == web::kSearchRefused);
        CHECK(access.search("empty").text == "No results.");
        // A page comes in pieces that fit the window, so the "more" note never skips text.
        site.pages["https://docs.example/long"] = {200, "text/plain", "", std::string(25000, 'a'), false};
        CHECK(ends_with(access.fetch("https://docs.example/long", 0, nullptr, 12607).text, "(more: call web_fetch with offset 12607)"));
    }

    // §6: a compaction is a thread line, not a "Mason caught" entry; the reading never goes above the window.
    CHECK(compaction::line(26000, 14000) == "Context compacted · 26k → 14k" && compaction::line(0, 14000) == "Context compacted");
    CHECK(caught::outcome({{"compaction", "", "", ""}, {"loop", "", "", ""}}) == "Mason caught 1: 1 loop stopped" && caught::outcome({{"compaction", "", "", ""}}).empty());
    {
        RunProgress over;
        over.prompt_tokens = 37000;
        over.window = 32768;
        const std::vector<std::string> strip = over.strip();
        CHECK(!strip.empty() && starts_with(strip.back(), records::thousands(32768) + " / "));
    }

    // Through the agent: a write answers with one line; long command output keeps its start and end.
    {
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {call("write_file", {{"path", "notes.txt"}, {"content", "one\ntwo\n"}}),
                         call("run_shell", {{"command", "seq 1 20000"}}), say("Done.")};
        std::vector<ApprovalRequest> asked;
        Agent(store, model, [&](const ApprovalRequest& request) { asked.push_back(request); return true; }, [](const AgentEvent&) {}).run(session, "Write notes and count.");
        CHECK(model.seen.size() == 3);
        if (model.seen.size() == 3) {
            CHECK(model.seen[1].back().role == "tool" && starts_with(model.seen[1].back().content, "Created notes.txt (+2 −0)."));
            CHECK(model.seen[1].back().content.find("1\tone") == std::string::npos);
            const std::string& counted = model.seen[2].back().content;
            CHECK(starts_with(counted, "exit 0\n1\n2\n") && counted.find("20000") != std::string::npos && utf8_length(counted) < 13107 + 400);
            CHECK(counted.find("characters left out of the middle to fit the model's context.") != std::string::npos);
        }
        // §4: the ask's title is the command as written, headed "Run this command?", with the shell and folder under it.
        CHECK(!asked.empty() && asked.back().heading == "Run this command?" && asked.back().title == "seq 1 20000" && asked.back().detail == "bash · in the project");
    }
    CHECK(command_ask::where("/bin/bash", "/home/me/Pformer", "/home/me/Pformer/PerfMonitor") == "bash · in PerfMonitor");
    CHECK(command_ask::where("", "/home/me/Pformer", ".") == "in the project");
    CHECK(command_ask::line("dotnet", {"build", "-c", "Release", "my app"}) == "dotnet build -c Release 'my app'");
    {
        // A run that compacts shows one muted line where it happened, and nothing on the ledger.
        SessionStore store(box.home);
        Session busy = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
        ScriptedModel answers;
        for (int number = 1; number <= 4; number++) answers.replies.push_back(say("Answer."));
        for (int number = 1; number <= 4; number++) Agent(store, answers, nullptr, [](const AgentEvent&) {}).run(busy, "question " + std::to_string(number));
        busy.prompt_tokens = 900;
        ScriptedModel model;
        model.window = 1000;
        model.replies = {say("Earlier: questions were answered."), say("Five.")};
        std::vector<AgentEvent> events;
        Agent(store, model, nullptr, [&](const AgentEvent& event) { events.push_back(event); }).run(busy, "fifth question");
        CHECK(busy.compactions == 1);
        const auto line = std::find_if(busy.turns.back().notes.begin(), busy.turns.back().notes.end(), [](const TurnNote& note) { return note.kind == "check" && note.state == kNoteState; });
        // The 900 tokens of the last prompt, and what was said since.
        CHECK(line != busy.turns.back().notes.end() && line->text.rfind("Context compacted · 9", 0) == 0 && line->text.find(" → ") != std::string::npos);
        CHECK(std::none_of(busy.caught.begin(), busy.caught.end(), [](const Caught& entry) { return entry.kind == "compaction"; }));
        CHECK(std::none_of(events.begin(), events.end(), [](const AgentEvent& event) { return event.kind == AgentEvent::Kind::Caught; }));
        // Live and replayed, it is a check row in the note state: no mark, no time.
        live::Turn shown = live::replay(busy.turns.back(), {});
        CHECK(std::any_of(shown.items.begin(), shown.items.end(), [](const live::Item& item) { return item.kind == live::ItemKind::Check && item.state == kNoteState && starts_with(item.text, "Context compacted"); }));
    }
}

#include "design_tests.inc"
#include "run_fixes_tests.inc"
#include "discover.hpp"
#include "models_tests.inc"
#include "shared_memory_tests.inc"
#include "hub_model_tests.inc"
#include <cmath>
#include "design_live_tests.inc"
#include "discover_tests.inc"
#include "model_pages_tests.inc"
#include "sanitized_export_tests.inc"
#include "turn_places_tests.inc"
#include "mcp_server_tests.inc"
#include "long_text_tests.inc"
#include "sandbox_worktree_tests.inc"
#include "sandbox_question_tests.inc"
#include "model_reply_tests.inc"
#include "kept_thinking_tests.inc"
#include "tool_failure_tests.inc"
#include "after_no_tests.inc"
#include "web_page_text_tests.inc"
#include "prompt_size.hpp"
#include "prompt_size_tests.inc"
#include "small_context_tests.inc"
#include "number_text_tests.inc"
#include "undrawn_block_tests.inc"
#include "removed_server_tests.inc"
#include "restart_tests.inc"
#include "session_lock_tests.inc"
#include "session_changes_tests.inc"
#include "text_call_tests.inc"
#include "cut_off_reply_tests.inc"
#include "saved_rules_tests.inc"
#include "download_break_tests.inc"
#include "model_update_tests.inc"
#include "damaged_file_tests.inc"
#include "schedule_tests.inc"
#include "computer_focus_tests.inc"
#include "undo_commit_tests.inc"
#include "run_commit_tests.inc"
#include "commit_in_a_folder_tests.inc"
#include "commit_lfs_tests.inc"
#include "delivery_in_a_folder_tests.inc"
#include "message_box_tests.inc"
#include "session_list_tests.inc"
#include "rules_in_runs_tests.inc"
#include "unread_rules_tests.inc"
#include "visible_tests.inc"
#include "page_rules_tests.inc"
#include "saved_prompt_tests.inc"
#include "llama_build_tests.inc"
#include "server_key_tests.inc"
#include "background_command_tests.inc"
#include "own_git_tests.inc"
#include "edit_apply_tests.inc"
#include "apply_run_tests.inc"
#include "trust_tests.inc"
#include "typing_tests.inc"
#include "chat_start_tests.inc"
#include "sandbox_git_tests.inc"
#include "stand_in_tests.inc"
#include "two_masons_tests.inc"
#include "git_links_tests.inc"
#include "worktree_prune_tests.inc"
#include "own_programs_tests.inc"
#include "linked_names_tests.inc"
#include "waiting_summary_tests.inc"
#include "chat_shortening_tests.inc"
#include "chat_room_tests.inc"
#include "saved_file_tests.inc"
#include "unread_internet_tests.inc"
#include "odd_reply_tests.inc"
#include "stream_end_tests.inc"
#include "written_value_tests.inc"
#include "parameter_end_tests.inc"
#include "repeating_reply_tests.inc"
#include "faster_reply_tests.inc"
#include "deep_json_tests.inc"
#include "hook_limit_tests.inc"
#include "silent_server_tests.inc"
#include "command_folder_tests.inc"
#include "exec_settings_tests.inc"
#include "copy_choices_tests.inc"
#include "notes_in_a_copy_tests.inc"
#include "terminal_lines_tests.inc"
#include "workflow_file_tests.inc"
#include "named_servers_tests.inc"
#include "hidden_in_a_copy_tests.inc"
#include "project_choices_tests.inc"
#include "host_question_tests.inc"
#include "stop_question_tests.inc"

int main(int argc, char** argv) {
    // Inside the sandbox this program is started as the forwarder to Mason's network relay.
    if (const auto forwarded = mason::network::maybe_forward(argc, argv)) return *forwarded;
    // And as another mason, by the test of Esc.
    if (const auto ended = maybe_on_screen(argc, argv)) return *ended;
    const std::pair<const char*, void (*)()> tests[] = {
        {"saved rules: the shared cases", test_saved_rules_shared}, {"saved rules: commands", test_saved_rules_commands}, {"saved rules: words", test_saved_rules_words}, {"saved rules: edits", test_saved_rules_edits}, {"saved rules: making one", test_saved_rules_making},
        {"saved rules: a file that can't be read", test_unread_rules}, {"saved rules: that file in a run", test_unread_rules_in_runs}, {"saved rules: hosts", test_rules_for_hosts},
        {"saved rules: in mason exec", test_choices_in_exec}, {"saved rules: Always in Chat", test_always_in_chat_not_saved},
        {"saved rules: edits in a run", test_rules_edits_in_runs}, {"saved rules: commands in a run", test_rules_commands_in_runs}, {"saved rules: a copy follows its project", test_rules_follow_the_project},
        {"visible text", test_visible_text}, {"visible text: a terminal", test_terminal_output},
        {"long chats: twenty questions", test_chat_twenty_questions}, {"long chats: a question without an answer", test_chat_unanswered_question},
        {"long chats: long messages", test_chat_long_messages}, {"long chats: large, small and unknown contexts", test_chat_other_contexts},
        {"long chats: pages the model reads", test_chat_pages_fit}, {"long chats: the request for a summary", test_chat_summary_request},
        {"long chats: what the user is told", test_chat_context_note}, {"long chats: the user's own words", test_chat_own_words}, {"long chats: what the model thought", test_chat_kept_thinking},
        {"long chats: the answer's room", test_chat_answer_room},
        {"long chats: saved by an earlier version", test_chat_of_an_earlier_version},
        {"visible text: a background run's question", test_background_question},
        {"sanitized export: what is a secret", test_sanitized_texts}, {"sanitized export: the copy", test_sanitized_copy}, {"sanitized export: a long session", test_sanitized_speed},
        {"computer use: typing and what is in front", test_typing_stops_when_another_app_comes_to_the_front}, {"computer use: keys and what is in front", test_keys_stop_when_another_app_comes_to_the_front}, {"computer use: clicks and what is in front", test_clicks_stop_when_another_app_comes_to_the_front},
        {"computer use: password boxes", test_password_boxes_take_no_keys}, {"computer use: a closed question", test_a_closed_question_leaves_the_other_session_alone},
        {"computer use: taken over and used again", test_the_computer_is_taken_over_and_used_again}, {"computer use: an app's control", test_an_apps_control_takes_the_computer},
        {"computer use: two sessions of one Mason", test_two_sessions_of_one_mason}, {"computer use: Esc and two programs", test_escape_goes_with_the_computer},
        {"saved files: a damaged session", test_damaged_session},
        {"saved files: a damaged chat", test_damaged_chat},
        {"saved files: what the user entered", test_saved_by_the_user}, {"saved files: lists that can't be read", test_unreadable_lists_say_so}, {"saved files: a policy and notes that can't be read", test_unreadable_policy},
        {"saved files: what Mason remembers", test_saved_by_mason}, {"saved files: an Always that can't be saved", test_always_that_cannot_be_saved}, {"saved files: reading and changing", test_saved_file_helper},
        {"saved files: an internet setting that can't be read", test_unread_internet},
        {"schedules: each on its own", test_schedules_alone}, {"schedules: a list that can't be read", test_unreadable_schedules},
        {"chat: mason chat has a chat of its own", test_chat_of_its_own},
        {"typing: characters, keys and pasted text", test_typing_presses}, {"typing: a question", test_typing_and_questions}, {"typing: what is shown", test_typing_shown}, {"typing: a message that is too long", test_typing_too_long},
        {"trust: the list of folders", test_trusted_folders}, {"trust: the first start", test_trust_first_start}, {"trust: folders Mason makes", test_trusted_copies}, {"trust: imports", test_imports},
        {"trust: a run nobody was asked about", test_untrusted_run}, {"trust: a workflow before a check", test_workflow_before_check}, {"trust: a milestone's check", test_milestone_rules}, {"trust: the project's server", test_project_server}, {"trust: exec", test_exec_left_out},
        {"sandbox: what stands in for missing files, and Git", test_stand_ins_and_git}, {"sandbox: what stands in, and the user's ignore file", test_stand_ins_and_the_users_ignore_file},
        {"sandbox: what stands in is no repository", test_stand_ins_are_no_repository},
        {"sandbox: what stands in, with two Masons", test_stand_ins_of_two_masons},
        {"sandbox: links in Git's folder", test_links_in_git_folders},
        {"sandbox: worktrees that commands don't see", test_worktrees_out_of_sight},
        {"Mason's own programs: which are found", test_own_programs_found}, {"Mason's own programs: which are started", test_own_programs_used},
        {"excluded content under another name", test_linked_names},
        {"undo: a waiting summary stays", test_waiting_summary},
        {"background runs: the project's notes", test_notes_in_a_copy},
        {"background runs: hidden and writable paths", test_hidden_in_a_copy},
        {"experiments: begin with the project's choices", test_experiment_choices}, {"experiments: none while a choice can't be read", test_experiment_without_choices},
        {"experiments: a folder in a deleted file's place", test_experiment_after_deleting},
        {"language servers: a list that can't be read", test_named_servers},
        {"terminal: /export with a name and a word", test_export_line},
        {"terminal: the session after another one", test_session_after_another},
        {"sandbox: Git's own files, listed", test_sandbox_git_files}, {"sandbox: Git's own files, kept", test_sandbox_git_commands},
        {"one program per session: the lock", test_session_lock}, {"one program per session: the newest free one", test_session_newest_free}, {"one program per session: the app's window", test_session_window}, {"one program per session: named ones", test_session_named_elsewhere},
        {"one program per session: commands that leave it alone", test_commands_that_leave_a_session_alone},
        {"rewind and fork: the request's place", test_turn_places}, {"rewind and fork: a shortened conversation", test_turn_places_shortened}, {"rewind and fork: sessions without places", test_turn_places_of_old_sessions},
        {"workspace", test_workspace}, {"diff", test_diff}, {"stream and endpoint", test_stream_and_endpoint}, {"tool call recovery", test_recovery},
        {"agent edit and undo", test_agent_edit_undo}, {"agent refusals", test_agent_refusals}, {"repeat stop", test_repeat_stop}, {"agent run regressions", test_agent_run_regressions}, {"run endings", test_run_endings}, {"scenes", test_scenes}, {"moments", test_moments},{"stuck models and the time limit", test_stuck_and_time_limit},{"commands and rules", test_commands_and_rules},
        {"undo of command changes", test_undo_of_command_changes}, {"snapshot same-tick edit", test_snapshot_same_tick_edit}, {"custom agents and commands", test_custom_agents_and_commands}, {"CLI parity", test_cli_parity}, {"automatic compaction toggle", test_automatic_compaction_toggle}, {"a server that refuses tools", test_tool_refusal}, {"compaction", test_compaction}, {"MCP servers", test_mcp}, {"chat", test_chat}, {"queue and steer", test_queue_and_steer}, {"schedules", test_schedules}, {"extra tools", test_extra_tools}, {"browser checks", test_browser}, {"comments and milestones", test_planning}, {"Transformers models", test_transformers}, {"computer use: the engine", test_computer_use_engine}, {"computer use: the agent", test_computer_use_agent}, {"review and scoring", test_review_and_scoring}, {"fork, export and import", test_transfer}, {"code navigation", test_navigation}, {"project notes", test_project_notes}, {"note limits", test_note_limits}, {"suggest_note", test_suggest_note}, {"dismissed notes", test_dismissed_notes}, {"palette", test_palette}, {"theme families", test_theme_families}, {"graphics reading", test_gpu_reading}, {"generation settings", test_generation_settings}, {"tool groups", test_tool_groups}, {"skills", test_skills}, {"the web tools", test_web}, {"search providers", test_search_providers}, {"the tool catalogue", test_tool_catalogue}, {"chat tools", test_chat_tools}, {"language servers", test_language_servers}, {"access and tools", test_access_and_tools}, {"full access and session allow", test_full_access}, {"update notices", test_update_notices}, {"stoppable daily checks", test_stoppable_checks}, {"updates, llama.cpp and ready models", test_updates_and_models}, {"harness fixes", test_harness_fixes}, {"model abilities and records", test_model_abilities_and_records}, {"the caught ledger", test_caught_ledger}, {"the changes card", test_changes_card}, {"what older versions left", test_older_versions}, {"keep and undo", test_keep_and_undo},
        {"Discover: the shared examples", test_discover_examples}, {"Discover: fits and search", test_discover_rules}, {"Discover: reading Hugging Face", test_discover_reader}, {"Discover: words in the terminal", test_discover_terminal}, {"model pages: the shared examples", test_pages_examples}, {"model pages: what fits", test_pages_fits}, {"model pages: nothing else open", test_nothing_else_open}, {"model pages: the card beside another build", test_card_beside}, {"model pages: builds that couldn't be read", test_unread_builds}, {"model pages: exact fits before a download", test_exact_fits_before_a_download},
        {"helpers", test_helpers}, {"GPU turns", test_gpu_turns}, {"background runs", test_background_runs}, {"background runs without Git", test_background_without_git},
        {"shell", test_shell}, {"model logs", test_model_logs}, {"sandbox", test_sandbox}, {"sha-256 and models", test_sha_and_models}, {"model memory and fit", test_model_memory},
        {"Models page: picks and fit", test_models_page_picks}, {"Models page: library and abilities", test_models_page_library}, {"Models page: the speed measured here", test_models_page_speed},
        {"engine devices", test_engine_devices}, {"shared memory: the card", test_shared_card}, {"several cards", test_several_cards}, {"just enough for coding", test_just_enough_for_coding}, {"below the coding floor", test_below_the_floor}, {"the same memory arguments", test_same_memory_arguments}, {"exact needs", test_exact_needs}, {"large headers", test_large_headers}, {"tensor estimate", test_tensor_estimate}, {"cut-off files", test_cut_off_files}, {"templates that call tools", test_template_tools}, {"recommended settings", test_recommended_sampling}, {"a model on Hugging Face", test_model_on_hugging_face}, {"one model: the card", test_model_card}, {"one model: sizes, best fit and the coding floor", test_model_sizes}, {"one model: names, fits and what it can do", test_model_words}, {"one model: folders and files", test_model_folders}, {"one model: several loaded", test_loaded_models}, {"one model: the Files and Engine panels", test_model_panels},
        {"one model: thinking and old files", test_thinking_choice}, {"one model: a picture it can't read", test_read_images_ask},
        {"downloads that pause and resume", test_resumable_downloads}, {"thinking for planning only", test_thinking_for_planning}, {"a draft session's sidebar row", test_draft_session_row}, {"live runs", test_live_runs}, {"rewind to here", test_rewind}, {"changes filter", test_changes_filter}, {"rich replies", test_rich_replies}, {"step out of the sandbox", test_step_out}, {"files and @ mentions", test_file_mentions}, {"harness speed", test_harness_speed}, {"review fixes", test_review_fixes},
        {"sandbox escapes", test_sandbox_escapes}, {"sandbox through every shell", test_sandbox_shells}, {"harness parity", test_harness_parity}, {"harness parity gaps", test_harness_parity_gaps}, {"agent loop", test_agent_loop}, {"small-model harness", test_small_model_harness}, {"harness like Codex and Claude", test_harness_like_codex_claude}, {"no model, no send", test_no_model_no_send},
        {"design: state from files", test_design_state}, {"design: the aligned canvas", test_design_board}, {"design: look and match", test_design_look}, {"design: the watcher", test_design_watcher}, {"design: comments, text, knobs and variants", test_design_edits}, {"design: cards and skills", test_design_cards_and_skills}, {"design: rendering and export", test_design_render_and_export}, {"design: the agent and the CLI", test_design_agent_and_cli}, {"design: variants side by side", test_design_variants_side_by_side},
        {"design: questions of variants wait in line", test_design_variants_questions},
        {"run fixes: thoughts folded", test_run_fixes_thoughts}, {"run fixes: steer shown at once", test_run_fixes_steer}, {"run fixes: context and KV estimate", test_run_fixes_context},
        {"run fixes: clearing old tool results", test_run_fixes_clearing}, {"kept thinking", test_kept_thinking}, {"model updates", test_model_updates}, {"run fixes: projector one folder up", test_run_fixes_projector}, {"run fixes: view_design", test_run_fixes_view_design},
        {"run fixes: starting a design", test_run_fixes_start_design},
        {"design live: side by side", test_design_live_side_by_side}, {"design live: checked frames", test_design_live_check}, {"design live: compare", test_design_live_compare},
        {"design live: select and adjust", test_design_live_select}, {"design live: system from code", test_design_live_system}, {"design live: versions", test_design_live_versions},
        {"design live: a file that can't be read", test_design_live_unreadable},
        {"downloads that break", test_downloads_that_break},
        {"saved prompts", test_saved_prompts},
        {"faster replies: what a build can be told", test_faster_replies_words}, {"faster replies: files", test_faster_replies_files},
        {"faster replies: where a model goes", test_faster_replies_places}, {"faster replies: starts", test_faster_replies_starts},
        {"replaced llama.cpp builds", test_replaced_builds},
        {"model server keys", test_server_keys},
        {"MCP servers: programs", test_mcp_programs}, {"MCP servers: conversation", test_mcp_conversation}, {"MCP servers: over HTTP", test_mcp_over_http}, {"MCP servers: import", test_mcp_import},
        {"design live: guided start", test_design_live_start}, {"design live: draw", test_design_live_draw}, {"design live: links and Play", test_design_live_play},
        {"long text: patterns", test_patterns}, {"long text: lines of 10 MB", test_long_lines}, {"long text: rows of dashes", test_rows_of_dashes},
        {"long text: where lines wrap", test_where_long_lines_wrap},
        {"sandbox: a background run's own copy", test_background_copies_in_sandbox},
        {"sandbox: the second try", test_second_try},
        {"empty replies", test_empty_replies}, {"the server's own words", test_server_words}, {"empty summaries", test_empty_summaries},
        {"workflows: a file that can't be read", test_workflow_file}, {"tool failures", test_tool_failures}, {"tool failures: a question that waits", test_waiting_for_you},
        {"after a no", test_after_no}, {"after a no: hosts", test_after_no_hosts},
        {"questions in line", test_question_line}, {"questions in line: what the relay asks", test_relay_questions}, {"questions in line: a site a command wants", test_host_questions_in_a_run},
        {"questions in line: the ones that wait", test_questions_that_wait}, {"questions in line: a background run", test_background_answers}, {"questions in line: Stop is no no", test_stop_at_a_question},
        {"web page text", test_web_page_text},
        {"how large a prompt is", test_prompt_size},
        {"small context: a long chat", test_long_chat}, {"small context: a long run", test_long_run_in_small_context},
        {"small context: smaller than before", test_smaller_context}, {"small context: a prompt that is turned down", test_refused_prompt},
        {"small context: what the model has not answered yet", test_unanswered_results}, {"small context: a server that sends no counts", test_server_without_counts},
        {"numbers in text", test_numbers_in_text},
        {"rich blocks: shown as their source", test_undrawn_blocks}, {"rich blocks: limits", test_block_limits}, {"rich blocks: scrambled", test_scrambled_blocks},
        {"a removed model server", test_removed_server},
        {"restart after an update", test_restart_after_update}, {"the archive of an update", test_update_archive},
        {"pages of the project load only from this computer", test_page_rules},
        {"what is typed after /bg", test_bg_words}, {"/bg answers several runs", test_bg_runs},
        {"changes during a run", test_changes_during_a_run},
        {"calls as text: between quotes", test_text_calls_between_quotes}, {"calls as text: every format", test_text_call_formats}, {"calls as text: only mentioned", test_text_call_mentions}, {"calls as text: long replies", test_long_text_calls},
        {"cut-off replies", test_cut_off_replies}, {"cut-off replies: from the server", test_cut_off_streams},
        {"commit after a run: files that were open", test_run_commit_and_open_files}, {"commit after a run: files saved meanwhile", test_run_commit_and_files_saved_meanwhile}, {"commit after a run: files in another form", test_run_commit_and_files_in_another_form},
        {"commit after a run: a pause", test_run_commit_and_a_pause},
        {"commit after a run: after one that wasn't committed", test_run_commit_after_an_uncommitted_run}, {"commit after a run: commits it makes itself", test_run_commit_after_its_own_commits},
        {"commit after a run: why there is none", test_run_commit_reasons}, {"commit after a run: what the session keeps", test_run_commit_and_the_session},
        {"commit after a run: a folder inside a repository", test_commit_in_a_folder}, {"commit after a run: other kinds of such folders", test_commit_in_a_folder_of_other_kinds},
        {"commit after a run: a picture nobody changed", test_commit_of_a_picture_nobody_changed},
        {"commit and pull request: a folder inside a repository", test_delivery_in_a_folder},
        {"undo: what the ignore rules hide", test_undo_and_ignored_files}, {"undo: what the run itself hides", test_undo_of_newly_ignored_files}, {"undo: what can't be read any more", test_undo_of_unreadable_files}, {"undo: past commits", test_undo_past_commits}, {"undo: commit after a run", test_commit_after_own_commits}, {"undo: old records and long lists", test_undo_of_old_records}, {"undo: Redo goes forward in the same order", test_redo_order}, {"undo: what you did in between", test_work_between_requests}, {"undo: the commit holds every file", test_commit_holds_every_file}, {"undo: what you saved during a run", test_undo_of_what_you_saved_during_a_run}, {"undo: a change in the Design tab", test_undo_and_the_design_tab}, {"undo: one part of a change", test_undo_of_one_part}, {"undo: a script can still be run", test_undo_and_scripts}, {"undo: what a hook made of an edit", test_undo_of_what_a_hook_made},
        {"message boxes", test_message_boxes},
        {"session list marks", test_session_list_marks},
        {"Mason's own Git calls: programs", test_own_git_programs}, {"Mason's own Git calls: the commit", test_own_git_commit}, {"Mason's own Git calls: Git LFS", test_own_git_lfs},
        {"a file saved while its card is open", test_saved_while_waiting}, {"apply_patch: places, endings and sections", test_patches}, {"apply_patch: a file that can't be written", test_partly_written_patch}, {"edits keep line endings", test_edits_keep_line_endings}, {"the question for a long edit", test_long_edit_questions}, {"applying a background run file by file", test_background_files_whole},
        {"odd replies", test_odd_replies}, {"odd replies: in runs", test_odd_replies_in_runs},
        {"odd replies: how a stream ends", test_stream_ends},
        {"calls as text: values that are text", test_written_values},
        {"calls as text: where a value ends", test_parameter_ends},
        {"repeating replies: the shared cases", test_repeating_texts}, {"repeating replies: in runs and Chat", test_repeating_replies},
        {"models squeezed too far", test_squeezed_models},
        {"JSON that nests too deep", test_deep_json},
        {"hooks: their limit and Stop", test_hooks_end_in_time},
        {"MCP servers: silent ones", test_silent_servers},
        {"a command's own folder", test_command_folder},
        {"mason exec: your settings", test_settings_in_exec},
        {"a background run's copy: the project's choices", test_choices_in_a_copy},
        {"applying a background run byte for byte", test_background_files_as_bytes}, {"applying a background run: files that became links", test_background_files_and_links}, {"applying a background run after you went on working", test_background_files_meanwhile}, {"applying a background run: your Git settings for diffs", test_diff_settings_change_nothing}, {"applying a background run: where a change may go", test_places_of_a_change}, {"applying a background run: among equal lines", test_equal_places}, {"applying a background run: some of its changes", test_chosen_parts},
    };
    // MASON_TEST_ONLY=name runs the tests whose name contains it.
    const char* only = std::getenv("MASON_TEST_ONLY");
    for (const auto& [name, function] : tests) {
        if (only && *only && std::string(name).find(only) == std::string::npos) continue;
        const int before = failures;
        // Flush before entering the test so a timeout leaves the active case in the CI log.
        std::cout << "run     " << name << std::endl;
        const auto started = std::chrono::steady_clock::now();
        try {
            function();
        } catch (const std::exception& error) {
            failures++;
            std::cerr << "  FAILED with an unexpected error: " << error.what() << "\n";
        }
        const auto elapsed = std::chrono::steady_clock::now() - started;
        std::cout << (failures == before ? "ok      " : "FAILED  ") << name
                  << " (" << std::chrono::duration_cast<std::chrono::milliseconds>(elapsed).count() << " ms)" << std::endl;
    }
    std::cout << (failures == 0 ? "All tests passed." : std::to_string(failures) + " check(s) failed.") << "\n";
    return failures == 0 ? 0 : 1;
}
