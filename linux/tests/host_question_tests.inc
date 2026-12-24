// A question about a site that a command wants to reach waits in line with the request's other questions, and goes when its
// command has ended, on Stop and at the end of the run (docs/design/review-fixes.md §16).
#include "open_question.hpp"

namespace {
void pause(int milliseconds) { std::this_thread::sleep_for(std::chrono::milliseconds(milliseconds)); }
/// Waits up to ten seconds for something that happens on another thread.
bool soon(const std::function<bool()>& there) {
    for (int i = 0; i < 1000 && !there(); i++) pause(10);
    return there();
}

/// A connection to a relay, as a command in the sandbox makes one.
struct RelayClient {
    int descriptor = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    RelayClient(NetworkRelay& relay, const std::string& host) {
        sockaddr_un address{};
        address.sun_family = AF_UNIX;
        std::snprintf(address.sun_path, sizeof address.sun_path, "%s", relay.socket_path().c_str());
        const std::string request = "CONNECT " + host + ":443 HTTP/1.1\r\n\r\n";
        if (connect(descriptor, reinterpret_cast<sockaddr*>(&address), sizeof address) != 0 || send(descriptor, request.data(), request.size(), MSG_NOSIGNAL) < 0) std::cerr << "  no connection to the relay\n";
    }
    ~RelayClient() { close(descriptor); }
    /// What comes next, "closed" when the relay has hung up, or "nothing" when neither happens in time.
    std::string next(int milliseconds) {
        pollfd waiting{descriptor, POLLIN, 0};
        if (poll(&waiting, 1, milliseconds) <= 0) return "nothing";
        char buffer[512];
        const ssize_t count = recv(descriptor, buffer, sizeof buffer, 0);
        return count > 0 ? std::string(buffer, static_cast<size_t>(count)) : "closed";
    }
};

/// Asks Mason's relay for a site from inside the sandbox, and waits so many seconds for the answer.
const char* const kReach =
    "import socket,sys\n"
    "s=socket.create_connection(('127.0.0.1', 3128), timeout=float(sys.argv[2]))\n"
    "s.sendall(('CONNECT '+sys.argv[1]+':443 HTTP/1.1\\r\\n\\r\\n').encode())\n"
    "try:\n  print(s.recv(64).decode('latin-1') or 'closed')\n"
    "except socket.timeout:\n  print('gave up')\n";
bool can_reach(const Workspace& workspace) {
    if (shell::sandbox_available() && shell::run("command -v python3", workspace, false, 10).exit_code == 0) return true;
    std::cout << "  (python3 or the sandbox is missing; the questions of a sandboxed command were not checked.)\n";
    return false;
}

/// The variants of a design, each on a client of its own: the first reply is `step` for its file, then it is done.
struct VariantModel : ChatModel {
    std::function<ModelReply(const std::string& file)> step;
    bool asked = false;
    std::string name() const override { return "scripted"; }
    std::unique_ptr<ChatModel> clone() const override {
        auto copy = std::make_unique<VariantModel>();
        copy->step = step;
        return copy;
    }
    ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>&, const std::function<void(const std::string&)>&, const CancelToken&) override {
        if (std::exchange(asked, true)) return say("Done.");
        for (const ChatMessage& message : messages) {
            const size_t start = message.content.find("Write design/home.v");
            if (start != std::string::npos) return step(message.content.substr(start + 6, std::string("design/home.v2.html").size()));
        }
        return say("No file was named.");
    }
};
}  // namespace

void test_question_line() {
    // Whoever gives up while waiting lets nobody pass the question that is open.
    {
        QuestionLine line;
        std::optional<QuestionLine::Place> first;
        first.emplace(line);
        std::atomic<bool> over{false}, up{true}, last_up{false};
        std::thread second([&] { up = QuestionLine::Place(line, [&] { return over.load(); }).up(); });
        pause(50);
        std::thread last([&] { last_up = QuestionLine::Place(line).up(); });
        pause(50);
        over = true;
        second.join();
        pause(150);
        CHECK(first->up() && !up && !last_up);
        first.reset();
        last.join();
        CHECK(last_up);
    }
    // Waits at the same time count once, and one that goes on counts already.
    {
        WaitClock clock;
        const auto began = std::chrono::steady_clock::now();
        {
            const WaitClock::Wait one(clock);
            pause(100);
            const WaitClock::Wait two(clock);
            pause(100);
            CHECK(clock.waited() >= std::chrono::milliseconds(195));
        }
        const std::chrono::milliseconds waited = clock.waited();
        CHECK(waited <= std::chrono::steady_clock::now() - began);
        pause(50);
        CHECK(clock.waited() == waited);
        clock.start_over();
        CHECK(clock.waited() == std::chrono::milliseconds(0));
    }
    // An answer reaches the question it was given to, and no other.
    {
        OpenQuestion<bool> question;
        std::atomic<bool> over{false};
        ApprovalRequest site{"network", "Reach one.example.com?", "", "one.example.com"};
        site.over = [&] { return over.load(); };
        std::optional<bool> answer = true;
        std::thread asking([&] { answer = question.ask(site); });
        CHECK(soon([&] { return question.now() != nullptr; }));
        const size_t gone = question.now() ? question.now()->number : 0;
        over = true;
        asking.join();
        CHECK(!answer && !question.now() && !question.answer(gone, true));
        std::thread next([&] { answer = question.ask({"run_command", "make", "", "make"}); });
        CHECK(soon([&] { return question.now() != nullptr; }));
        CHECK(!question.answer(gone, true) && question.now() && question.now()->title == "make");
        CHECK(question.now() && question.answer(question.now()->number, false) && !question.now());
        next.join();
        CHECK(answer == std::optional<bool>(false));
    }
}

void test_relay_questions() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    std::mutex lock;
    std::vector<std::string> asked;
    std::atomic<int> open{0};
    // The user leaves every question alone, so it ends only when it is taken back.
    const NetworkRelay::Approve patient = [&](const std::string& host, const CancelToken& over) -> std::optional<bool> {
        { const std::lock_guard<std::mutex> hold(lock); asked.push_back(host); }
        open++;
        const bool taken_back = soon([&] { return over->load(); });
        open--;
        return taken_back ? std::nullopt : std::optional<bool>(false);
    };
    const auto says = [](NetworkRelay& relay, const std::string& line) {
        const std::vector<std::string> receipts = relay.receipts();
        return std::count(receipts.begin(), receipts.end(), line);
    };
    {
        NetworkRelay relay(patient);
        // The question goes with its command. It counts as no "no" of the user's, so the next command's is asked again.
        for (int round = 1; round <= 2; round++) {
            std::optional<NetworkRelay::Command> command;
            command.emplace(relay);
            RelayClient one(relay, "slow.example.com"), two(relay, "slow.example.com");
            CHECK(soon([&] { return open == 1; }));
            CHECK(one.next(200) == "nothing");
            command.reset();
            CHECK(soon([&] { return open == 0; }) && one.next(2000) == "closed" && two.next(2000) == "closed");
            CHECK(asked == std::vector<std::string>(static_cast<size_t>(round), "slow.example.com") && says(relay, "not answered in time: slow.example.com") == round);
        }
        CHECK(says(relay, "denied by you: slow.example.com") == 0);
        // What a command left behind asks nothing once it has ended.
        CHECK(RelayClient(relay, "late.example.com").next(2000) == "closed" && asked.size() == 2);
    }
    // The relay ends with everything it started: the question, and a connection to a site that says nothing.
    {
        const int site = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_addr.s_addr = inet_addr("127.0.0.1");
        socklen_t size = sizeof address;
        CHECK(bind(site, reinterpret_cast<sockaddr*>(&address), size) == 0 && listen(site, 4) == 0 && getsockname(site, reinterpret_cast<sockaddr*>(&address), &size) == 0);
        const int port = ntohs(address.sin_port);
        auto relay = std::make_unique<NetworkRelay>([&](const std::string& host, const CancelToken& over) { return host == "quiet.example.com" ? std::optional<bool>(true) : patient(host, over); },
                                                    [port](const std::string&) { return std::vector<RelayAddress>{{{127, 0, 0, 1}, port}}; }, false);
        RelayClient quiet(*relay, "quiet.example.com"), waiting(*relay, "waiting.example.com");
        CHECK(starts_with(quiet.next(5000), "HTTP/1.1 200") && soon([&] { return open == 1; }));
        const auto began = std::chrono::steady_clock::now();
        relay.reset();
        CHECK(std::chrono::steady_clock::now() - began < std::chrono::seconds(3));
        CHECK(open == 0 && quiet.next(0) == "closed" && waiting.next(0) == "closed");
        close(site);
    }
}

void test_host_questions_in_a_run() {
    // One that is left alone goes with its command, and the next question has its own answer.
    StepRun run(Permission::Auto);
    if (!can_reach(Workspace(run.box.project.string()))) return;
    run.box.write("reach.py", kReach);
    std::atomic<int> open{0}, most{0};
    std::vector<std::string> answers;
    run.answer = [&](const ApprovalRequest& request) {
        most = std::max(most.load(), ++open);
        bool yes = false;
        if (request.tool != "network") yes = true;
        else if (answers.empty()) soon([&] { return request.over && request.over(); });
        answers.push_back(request.tool);
        open--;
        return yes;
    };
    run.run({call("run_command", {{"command", "python3 reach.py slow.example.com 1"}}),
             call("run_command", {{"command", "echo outside"}, {"outside_sandbox", true}, {"reason", "It needs the whole computer."}}),
             call("run_command", {{"command", "python3 reach.py slow.example.com 20"}}), call("run_command", {{"command", "python3 reach.py slow.example.com 20"}})});
    CHECK(run.went_on() && most == 1 && answers == (std::vector<std::string>{"network", "run_command", "network"}));
    CHECK(run.state(0) == "completed" && contains_text(run.told(0), "gave up") && contains_text(run.told(0), "[Network: not answered in time: slow.example.com]"));
    // A command outside the sandbox goes nowhere through the relay, so its result says nothing of that site.
    CHECK(run.state(1) == "completed" && contains_text(run.told(1), "outside") && !contains_text(run.told(1), "[Network:"));
    // It was no "no", so the site is asked about again; that answer is one, and it stands.
    CHECK(contains_text(run.told(2), "403") && contains_text(run.told(2), "denied by you: slow.example.com") && contains_text(run.told(3), "403"));

    // Stop ends the question that is open, and the run with it.
    Sandbox box;
    box.write("reach.py", kReach);
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::Auto);
    ScriptedModel model;
    model.replies = {call("run_command", {{"command", "python3 reach.py slow.example.com 60"}}), say("Done.")};
    model.delay_ms = 300;  // a model takes its time, so Stop comes before its next answer
    const CancelToken stop = make_cancel();
    std::atomic<bool> taken_back{false};
    std::chrono::steady_clock::time_point stopped;
    {
        Agent agent(store, model, [&](const ApprovalRequest& request) {
            stopped = std::chrono::steady_clock::now();
            stop->store(true);
            taken_back = soon([&] { return request.over && request.over(); });
            return false;
        }, [](const AgentEvent&) {});
        agent.run(session, "Do it.", stop);
    }
    CHECK(taken_back && session.state == "Stopped" && std::chrono::steady_clock::now() - stopped < std::chrono::seconds(5));
}

void test_questions_that_wait() {
    const auto variants = [](Permission level, const std::function<ModelReply(const std::string&)>& step, const std::function<bool(const ApprovalRequest&, Session&, const fs::path&)>& answer,
                             const std::function<void(const Session&, const fs::path&)>& prepare = nullptr, const CancelToken& stop = nullptr) {
        Sandbox box;
        box.write("design/home.html", "<h1>Home</h1>");
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), level);
        if (prepare) prepare(session, box.home);
        VariantModel model;
        model.step = step;
        std::vector<std::string> asked;
        Agent agent(store, model, [&](const ApprovalRequest& request) {
            asked.push_back(request.subject);
            return answer(request, session, box.home);
        }, [](const AgentEvent&) {});
        agent.run_variants(session, "design/home.html", 3, "", stop);
        size_t made = 0;
        for (const char* file : {"design/home.v2.html", "design/home.v3.html", "design/home.v4.html"}) made += fs::exists(box.project / file);
        return std::make_tuple(asked, made, session.state);
    };
    const auto writes = [](const std::string& file) { return call("write_file", {{"path", file}, {"content", "<h1>" + file + "</h1>"}}); };
    // A rule saved on the first card answers the ones behind it.
    {
        const auto [asked, made, state] = variants(Permission::ReviewEdits, writes, [](const ApprovalRequest&, Session& session, const fs::path& home) {
            pause(300);  // the others are in line by now
            ApprovalRules(home, session.listed_under()).add(saved_rules::kEdits, "design/");
            return true;
        });
        CHECK(asked.size() == 1 && made == 3 && state == "Completed");
    }
    // So does "Allow all commands this session".
    {
        const auto [asked, made, state] = variants(Permission::WorkspaceEdits, [](const std::string& file) { return call("run_command", {{"command", "touch " + file}}); },
                                                   [](const ApprovalRequest&, Session& session, const fs::path&) {
                                                       pause(300);
                                                       access_tools::set_commands_allowed(session.id, true);
                                                       return true;
                                                   });
        CHECK(asked.size() == 1 && made == 3 && state == "Completed");
    }
    // A no answers the same question of the others, and no other question.
    {
        const auto [asked, made, state] = variants(Permission::WorkspaceEdits, [](const std::string& file) {
            return call("run_command", {{"command", file == "design/home.v4.html" ? "touch other.txt" : "touch same.txt"}});
        }, [](const ApprovalRequest& request, Session&, const fs::path&) {
            pause(300);
            return request.subject == "touch other.txt";
        });
        CHECK(asked.size() == 2 && std::count(asked.begin(), asked.end(), "touch same.txt") == 1);
    }
    // Who has nothing to ask goes on while another one's question is open.
    {
        std::atomic<bool> open{false}, held_up{false};
        const auto [asked, made, state] = variants(Permission::ReviewEdits, [&](const std::string& file) {
            if (file == "design/home.v3.html") soon([&] { return open.load(); });
            return writes(file);
        }, [&](const ApprovalRequest&, Session& session, const fs::path&) {
            open = true;
            if (!soon([&] { return fs::exists(fs::path(session.workspace) / "design/home.v3.html"); })) held_up = true;
            return false;
        }, [](const Session& session, const fs::path& home) { ApprovalRules(home, session.listed_under()).add(saved_rules::kEdits, "design/home.v3.html"); });
        CHECK(asked.size() == 2 && made == 1 && !held_up);
    }
    // Stop answers all of them with no: the one that is open goes, and those behind it don't come up.
    {
        const CancelToken stop = make_cancel();
        std::atomic<bool> taken_back{false};
        const auto [asked, made, state] = variants(Permission::ReviewEdits, writes, [&](const ApprovalRequest& request, Session&, const fs::path&) {
            pause(300);
            stop->store(true);
            taken_back = soon([&] { return request.over && request.over(); });
            return false;
        }, nullptr, stop);
        CHECK(asked.size() == 1 && taken_back && made == 0 && state == "Stopped");
    }
}

void test_background_answers() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    const auto record = [&](const std::string& id, bool automatic) {
        fs::create_directories(box.home / "background-tasks" / id);
        write_file_atomic(box.home / "background-tasks" / id / "request.json", json{{"id", id}, {"workspace", workspace.root()}, {"prompt", "Do it."}, {"endpoint", {{"url", "http://127.0.0.1:1"}, {"model", "scripted"}}}, {"auto", automatic}}.dump());
    };
    const auto needs_ok = [&](const std::string& id, const std::string& before) {
        std::optional<TaskApproval> asked;
        soon([&] {
            try { asked = background::status(id, box.home).approval; } catch (const Error&) {}
            return asked && asked->id != before;
        });
        return asked.value_or(TaskApproval{});
    };
    // An answer is taken by the question it was given to; another one leaves it where it is.
    {
        const std::string id = "bbbbbbbb0001";
        record(id, false);
        ScriptedModel model;
        model.replies = {call("write_file", {{"path", "one.txt"}, {"content", "one\n"}}), call("write_file", {{"path", "two.txt"}, {"content", "two\n"}}), say("Done.")};
        int code = -1;
        std::thread worker([&] { code = background::work(id, box.home, &model); });
        const TaskApproval first = needs_ok(id, "");
        const fs::path decision = box.home / "background-tasks" / id / "decision.json";
        write_file_atomic(decision, json{{"request", "of-another"}, {"decision", "allow"}}.dump());
        pause(600);
        CHECK(fs::exists(decision) && background::status(id, box.home).state == background::kNeedsOk && !fs::exists(box.project / "one.txt"));
        background::decide(id, first.id, true, box.home);
        const TaskApproval second = needs_ok(id, first.id);
        CHECK(second.id != first.id && second.subject == "two.txt" && fs::exists(box.project / "one.txt"));
        background::decide(id, second.id, false, box.home);
        worker.join();
        CHECK(code == 0 && !fs::exists(box.project / "two.txt"));
    }
    // A site nobody answers about doesn't hold up the run once the command has ended.
    if (!can_reach(workspace)) return;
    const std::string id = "bbbbbbbb0002";
    record(id, true);
    box.write("reach.py", kReach);
    ScriptedModel model;
    model.replies = {call("run_command", {{"command", "python3 reach.py slow.example.com 2"}}), say("Done.")};
    int code = -1;
    std::thread worker([&] { code = background::work(id, box.home, &model); });
    CHECK(needs_ok(id, "").subject == "slow.example.com");
    worker.join();
    const TaskStatus done = background::status(id, box.home);
    CHECK(code == 0 && done.state == background::kDone && !done.approval && contains_text(model.seen.back().back().content, "not answered in time: slow.example.com"));
}
