// What is in front while Mason types and clicks, and two sessions that want the computer (docs/design/review-fixes.md §23).
#include <fcntl.h>
#include <poll.h>
#include <sys/wait.h>

namespace {

/// The stand-in computer, on which something happens while Mason works: `during` hears of every key, piece of text and
/// look at what is under a point.
struct MovingComputer : FakeComputer {
    std::function<void(const std::string&)> during;
    void tell(const std::string& what) { if (during) during(what); }
    void type(const std::string& text) override { FakeComputer::type(text); tell("type"); }
    void key(const std::string& keysym, bool down) override { FakeComputer::key(keysym, down); tell(down ? "down" : "up"); }
    std::string name_at(int x, int y) override { tell("name"); return FakeComputer::name_at(x, y); }
    computer::Image capture(const computer::Display& display, const std::function<bool(const computer::App&)>& shown) override { tell("capture"); return FakeComputer::capture(display, shown); }
    /// A window of the terminal comes up over the whole screen.
    void cover() { windows.push_back({windows[1].app, {0, 0, 2560, 1600}}); }
    size_t times(const std::string& entry) const { return static_cast<size_t>(std::count(log.begin(), log.end(), entry)); }
};

/// One request whose model makes one `computer` call; Paint is allowed, the terminal is not.
struct ComputerCall {
    Sandbox box;
    std::shared_ptr<MovingComputer> driver = std::make_shared<MovingComputer>();
    std::vector<int> answers;  ///< The answers to questions, in order; none is a question that was closed.
    std::vector<std::vector<std::string>> asked;
    ComputerCall() { computer::command("on", box.home); }

    Activity run(json actions, const std::function<void(const std::string&)>& during = nullptr) {
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        computer::allow_for_session(session.id, driver->windows[0].app);
        ScriptedModel model;
        model.replies = {call("computer", {{"actions", json::array({{{"action", "screenshot"}}})}}), call("computer", {{"actions", std::move(actions)}}), say("Done.")};
        // What happens only counts from the second call on: the first one took the screenshot.
        model.on_request = [&](size_t n) { if (n == 2) { driver->log.clear(); driver->during = during; } };
        Agent agent(store, model,
                    [&](const ApprovalRequest& request) {
                        asked.push_back(request.choices);
                        if (answers.empty()) return false;
                        *request.chosen = answers.front();
                        answers.erase(answers.begin());
                        return *request.chosen + 1 < static_cast<int>(request.choices.size());
                    },
                    [](const AgentEvent&) {});
        agent.set_computer(driver);
        agent.reads_images_override = true;
        agent.run(session, "Use Paint");
        computer::forget_session(session.id);
        return session.activities.back();
    }
};

const std::string kTerminalInFront = "Terminal is in front now, not Paint. Take a new screenshot.";

}  // namespace

static void test_typing_stops_when_another_app_comes_to_the_front() {
    // Text goes in pieces; what comes to the front meanwhile gets none of it.
    ComputerCall typing;
    std::string text;
    for (int i = 0; i < 30; i++) text += "0123456789";
    size_t pieces = 0;
    const Activity typed = typing.run({{{"action", "type"}, {"text", text}}, {{"action", "key"}, {"text", "Return"}}},
                                      [&](const std::string& what) { if (what == "type" && ++pieces == 2) typing.driver->focus = "terminal"; });
    CHECK(typing.driver->typed.size() == 32);
    CHECK(typed.result.find("1. type in Paint: failed — " + kTerminalInFront + " Mason stopped after 32 of 300 characters.\n2. key: not run (an earlier action failed)") != std::string::npos);
    CHECK(typed.subject.find("✕ " + kTerminalInFront) != std::string::npos);

    // The whole text arrives when nothing comes in between, whatever is in it.
    ComputerCall whole;
    const std::string letter = "Dear Zoë,\n\tyour order №7 is on its way — 日本語 😀\nBye";
    CHECK(whole.run({{{"action", "type"}, {"text", letter}}}).result.find("1. type in Paint: done") != std::string::npos && whole.driver->typed == letter);

    // The focus moves while Mason still looks for a password box: nothing is typed.
    struct Slow : MovingComputer {
        bool focus_is_password() override { focus = "terminal"; return false; }
    };
    ComputerCall early;
    early.driver = std::make_shared<Slow>();
    CHECK(early.run({{{"action", "type"}, {"text", "secret plan"}}}).result.find("1. type in Paint: failed — " + kTerminalInFront) != std::string::npos && early.driver->typed.empty());

    // A window that goes away leaves nothing in front.
    ComputerCall gone;
    size_t before = 0;
    const Activity closed = gone.run({{{"action", "type"}, {"text", text}}}, [&](const std::string& what) { if (what == "type" && ++before == 1) gone.driver->focus = "nothing"; });
    CHECK(closed.result.find("Paint is no longer in front. Take a new screenshot. Mason stopped after 16 of 300 characters.") != std::string::npos);

    // Esc in the middle of a long text stops it there.
    ComputerCall stopped;
    size_t typed_before = 0;
    const Activity esc = stopped.run({{{"action", "type"}, {"text", text}}}, [&](const std::string& what) { if (what == "type" && ++typed_before == 3) stopped.driver->escape(); });
    CHECK(stopped.driver->typed.size() == 48 && esc.result.find("1. type in Paint: failed — Stopped: the user pressed Esc.") != std::string::npos);
}

static void test_keys_stop_when_another_app_comes_to_the_front() {
    ComputerCall repeated;
    size_t presses = 0;
    const Activity result = repeated.run({{{"action", "key"}, {"text", "ctrl+w"}, {"repeat", 5}}}, [&](const std::string& what) { if (what == "up" && ++presses == 4) repeated.driver->focus = "terminal"; });
    CHECK(repeated.driver->times("key w down") == 2 && repeated.driver->times("key w up") == 2 && repeated.driver->times("key Control_L up") == 2);
    CHECK(result.result.find("1. key ctrl+w in Paint: failed — " + kTerminalInFront + " Mason stopped after 2 of 5 presses.") != std::string::npos);

    // A held key is let go as soon as another app is in front, not at the end of its time.
    ComputerCall held;
    const auto started = std::chrono::steady_clock::now();
    const Activity hold = held.run({{{"action", "hold_key"}, {"text", "shift+Down"}, {"duration", 8}}}, [&](const std::string& what) { if (what == "down") held.driver->focus = "terminal"; });
    CHECK(std::chrono::steady_clock::now() - started < std::chrono::seconds(5));
    CHECK(hold.result.find("1. hold_key shift+Down in Paint: failed — " + kTerminalInFront) != std::string::npos);
    CHECK(held.driver->log == (std::vector<std::string>{"key Shift_L down", "key Down down", "key Down up", "key Shift_L up"}));

    // A chord with a key that does not exist leaves nothing held down.
    struct Picky : MovingComputer {
        void key(const std::string& keysym, bool down) override {
            if (keysym == "nosuchkey") throw Error("There is no key named nosuchkey.");
            MovingComputer::key(keysym, down);
        }
    };
    ComputerCall unknown;
    unknown.driver = std::make_shared<Picky>();
    CHECK(unknown.run({{{"action", "key"}, {"text", "ctrl+nosuchkey"}}}).result.find("There is no key named nosuchkey.") != std::string::npos);
    CHECK(unknown.driver->log == (std::vector<std::string>{"key Control_L down", "key Control_L up"}));
}

static void test_clicks_stop_when_another_app_comes_to_the_front() {
    const json point = {150, 150};
    for (const std::string action : {"left_click", "right_click", "double_click"}) {
        // Reading what is under the point takes a while, and a window comes up there.
        ComputerCall click;
        const Activity result = click.run({{{"action", action}, {"coordinate", point}}}, [&](const std::string& what) { if (what == "name") click.driver->cover(); });
        CHECK(result.result.find(": failed — ") != std::string::npos && click.driver->times("button 1 down") + click.driver->times("button 3 down") == 0);
        // It comes up after every check, while the pointer goes there.
        struct Late : MovingComputer {
            void move(int x, int y) override { MovingComputer::move(x, y); cover(); }
        };
        ComputerCall late;
        late.driver = std::make_shared<Late>();
        CHECK(late.run({{{"action", action}, {"coordinate", point}}}).result.find("1. " + action + " in Paint: failed — " + kTerminalInFront) != std::string::npos);
        CHECK(late.driver->times("button 1 down") + late.driver->times("button 3 down") == 0);
    }
    // Keys held around a click are let go when it stops.
    struct Late : MovingComputer {
        void move(int x, int y) override { MovingComputer::move(x, y); cover(); }
    };
    ComputerCall with_ctrl;
    with_ctrl.driver = std::make_shared<Late>();
    with_ctrl.run({{{"action", "left_click"}, {"coordinate", point}, {"modifiers", "ctrl"}}});
    CHECK(with_ctrl.driver->times("key Control_L down") == 1 && with_ctrl.driver->times("key Control_L up") == 1 && with_ctrl.driver->times("button 1 down") == 0);

    // A drag: the button is not pressed when the window it starts on is covered, and what is dragged may only land in
    // an app that is allowed.
    ComputerCall drag;
    drag.driver = std::make_shared<Late>();
    CHECK(drag.run({{{"action", "left_click_drag"}, {"start_coordinate", {150, 150}}, {"coordinate", {200, 200}}}}).result.find(kTerminalInFront) != std::string::npos && drag.driver->times("button 1 down") == 0);
    ComputerCall across;
    const Activity landed = across.run({{{"action", "left_click_drag"}, {"start_coordinate", {150, 150}}, {"coordinate", {700, 100}}}});
    CHECK(landed.result.find("Terminal is not allowed this session. Call request_app_access first.") != std::string::npos && across.driver->times("button 1 down") == 0);
    ComputerCall inside;
    CHECK(inside.run({{{"action", "left_click_drag"}, {"start_coordinate", {150, 150}}, {"coordinate", {200, 200}}}}).result.find("in Paint: done") != std::string::npos && inside.driver->times("button 1 up") == 1);
}

static void test_password_boxes_take_no_keys() {
    const auto press = [](const std::string& action, const std::string& keys, bool password) {
        ComputerCall call;
        call.driver->password = password;
        const Activity result = call.run({{{"action", action}, {"text", keys}, {"duration", 0}}});
        const bool refused = result.result.find(computer::kPassword) != std::string::npos;
        // A refused key is not pressed at all.
        CHECK(refused == call.driver->log.empty());
        return !refused;
    };
    for (const std::string keys : {"a", "shift+B", "ctrl+v", "space", "BackSpace"}) CHECK(press("key", keys, false) && !press("key", keys, true));
    CHECK(!press("hold_key", "x", true) && press("hold_key", "x", false));
    // The way out of the box once the user has typed: Enter, Tab and Esc.
    for (const std::string keys : {"Return", "Tab", "shift+Tab", "Escape"}) CHECK(press("key", keys, true));

    // A Tab in the text goes to the next field; the rest stays out of it when that is a password box.
    ComputerCall form;
    const Activity filled = form.run({{{"action", "type"}, {"text", "kim@example.com\tsecret\n"}}}, [&](const std::string& what) { if (what == "type" && form.driver->typed.back() == '\t') form.driver->password = true; });
    CHECK(form.driver->typed == "kim@example.com\t");
    CHECK(filled.result.find(std::string("1. type in Paint: failed — ") + computer::kPassword + " Mason stopped after 16 of 23 characters.") != std::string::npos);
}

static void test_a_closed_question_leaves_the_other_session_alone() {
    // Another session, in a program that is running, has the computer.
    const auto hold = [](const Sandbox& box) { write_file_atomic(box.home / "computer-use.lock", json{{"pid", 1}, {"session", "other"}}.dump()); };
    const json look = {{{"action", "screenshot"}}};
    // Closed or Esc: it keeps the computer, and this session goes on once it is done.
    ComputerCall closed;
    hold(closed.box);
    const auto began = std::chrono::steady_clock::now();
    bool kept = true;
    std::thread other([&] {
        for (int i = 0; i < 12; i++) {
            std::this_thread::sleep_for(std::chrono::milliseconds(50));
            const std::optional<computer::Lock> user = computer::lock_holder(closed.box.home);
            kept = kept && user && user->session == "other";
        }
        std::error_code ignored;
        fs::remove(closed.box.home / "computer-use.lock", ignored);
    });
    const Activity waited = closed.run(look);
    other.join();
    CHECK(closed.asked.size() == 1 && closed.asked[0] == (std::vector<std::string>{"Stop it and continue", "Wait"}));
    CHECK(kept && std::chrono::steady_clock::now() - began >= std::chrono::milliseconds(600) && waited.state == "completed");

    // Only the button that says so takes it over, and this session goes on at once.
    ComputerCall pressed;
    pressed.answers = {0};
    hold(pressed.box);
    CHECK(pressed.run(look).state == "completed" && pressed.asked.size() == 1 && !computer::lock_holder(pressed.box.home));
}

namespace {

/// One session that uses the computer in request after request, while another one ("other") wants it too.
struct ComputerSession {
    Sandbox box;
    std::shared_ptr<MovingComputer> driver = std::make_shared<MovingComputer>();
    SessionStore store{box.home};
    Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
    std::vector<int> answers;              ///< As in ComputerCall.
    std::vector<std::string> asked, said;  ///< The questions, and what the status line said.
    bool unattended = false;
    ComputerSession() {
        computer::command("on", box.home);
        computer::allow_for_session(session.id, driver->windows[0].app);
    }
    ~ComputerSession() { computer::forget_session(session.id); }

    /// What the calls of one request did. `before` hears which of the replies is about to come.
    std::vector<Activity> run(std::deque<ModelReply> replies, const std::function<void(size_t)>& before = nullptr) {
        const long had = static_cast<long>(session.activities.size());
        ScriptedModel model;
        model.replies = std::move(replies);
        model.on_request = before;
        Agent agent(store, model,
                    [&](const ApprovalRequest& request) {
                        asked.push_back(request.title);
                        if (answers.empty()) return false;
                        *request.chosen = answers.front();
                        answers.erase(answers.begin());
                        return *request.chosen + 1 < static_cast<int>(request.choices.size());
                    },
                    [&](const AgentEvent& event) { if (event.kind == AgentEvent::Kind::Status) said.push_back(event.text); });
        agent.set_computer(driver);
        agent.reads_images_override = true;
        agent.unattended = unattended;
        agent.run(session, "Use Paint");
        return {session.activities.begin() + had, session.activities.end()};
    }
    /// The session that has the computer now.
    std::string user() const {
        const std::optional<computer::Lock> lock = computer::lock_holder(box.home);
        return lock ? lock->session : "";
    }
    void other_takes_over() { computer::take_lock(box.home, "other", true); }
    void other_is_done() { computer::release_lock(box.home, "other"); }
};

ModelReply use(json actions) { return call("computer", {{"actions", std::move(actions)}}); }

}  // namespace

static void test_the_computer_is_taken_over_and_used_again() {
    const json look = {{{"action", "screenshot"}}};
    ComputerSession mine;
    // It is this session's from its first use until the request ends, also between two calls.
    std::string between;
    mine.run({use(look), say("Done.")}, [&](size_t n) { if (n == 2) between = mine.user(); });
    CHECK(between == mine.session.id && mine.user().empty() && mine.asked.empty());

    // Taken over while this session types: nothing more is typed, the request goes on, and the other one keeps it.
    std::string text;
    for (int i = 0; i < 30; i++) text += "0123456789";
    size_t pieces = 0;
    mine.driver->during = [&](const std::string& what) { if (what == "type" && ++pieces == 2) mine.other_takes_over(); };
    std::vector<Activity> did = mine.run({use({{{"action", "type"}, {"text", text}}, {{"action", "key"}, {"text", "Return"}}}), say("Later, then.")});
    mine.driver->during = nullptr;
    CHECK(mine.driver->typed.size() == 32 && mine.user() == "other");
    CHECK(did[0].result.find("1. type in Paint: failed — Another session is using the computer.\n2. key: not run (an earlier action failed)") != std::string::npos);
    CHECK(mine.session.state == "Completed" && mine.asked.empty());

    // The next request asks as long as the other one has it, and Wait waits for its end.
    mine.answers = {1};
    std::thread other([&] {
        std::this_thread::sleep_for(std::chrono::milliseconds(500));
        mine.other_is_done();
    });
    did = mine.run({use(look), say("Done.")});
    other.join();
    CHECK(mine.asked == std::vector<std::string>{computer::kBusy} && did[0].state == "completed");
    CHECK(std::count(mine.said.begin(), mine.said.end(), "Waiting for the computer") == 1);

    // Once the other one is done, nothing is left that stops this session: not in the same request, not in a later one, and
    // no file that names it.
    mine.asked.clear();
    write_file_atomic(mine.box.home / "computer-use.stop", mine.session.id + "\n");
    did = mine.run({use(look), use(look), say("Done.")}, [&](size_t n) { if (n == 2) { mine.other_takes_over(); mine.other_is_done(); } });
    CHECK(did.size() == 2 && did[0].state == "completed" && did[1].state == "completed" && mine.asked.empty() && mine.session.state == "Completed");
}

static void test_an_apps_control_takes_the_computer() {
    const std::deque<ModelReply> press = {call("app_find", {{"app", "Paint"}}), call("app_act", {{"id", "c1"}, {"operation", "press"}}), say("Done.")};
    ComputerSession mine;
    mine.other_takes_over();
    // Nobody can answer: the control is left alone.
    mine.unattended = true;
    std::vector<Activity> did = mine.run(press);
    CHECK(did[1].state == "failed" && did[1].result == computer::kBusy && mine.driver->times("act c1 press ") == 0 && mine.user() == "other");
    // Taken over, it is pressed, and Esc stops the session from then on.
    mine.unattended = false;
    mine.answers = {0};
    bool watched = false;
    std::string user;
    did = mine.run(press, [&](size_t n) { if (n == 3) { watched = static_cast<bool>(mine.driver->escape); user = mine.user(); } });
    CHECK(mine.asked == std::vector<std::string>{computer::kBusy} && did[1].state == "completed" && mine.driver->times("act c1 press ") == 1);
    CHECK(watched && user == mine.session.id && mine.user().empty());
}

static void test_two_sessions_of_one_mason() {
    // They share its driver: when one of them ends, that must not end what the other one has started.
    Sandbox box;
    computer::command("on", box.home);
    const auto driver = std::make_shared<MovingComputer>();
    std::vector<std::string> stopped;
    const auto session = [&](const std::string& name) {
        auto run = std::make_unique<computer::Run>(driver, box.home, name, [](const std::string&, const std::string&, const std::vector<std::string>&) { return 0; }, nullptr);
        run->on_escape = [&stopped, name] { stopped.push_back(name); };
        return run;
    };
    const auto look = [](computer::Run& run) { return run.computer({{"actions", {{{"action", "screenshot"}}}}}, false, true, nullptr).failed == 0; };
    const auto first = session("first"), second = session("second");
    // The second one takes over and is done; the first one goes on, and Esc stops it again.
    CHECK(look(*first) && look(*second) && driver->hidden && !driver->restored);
    second->finish();
    CHECK(!driver->escape && driver->restored && !computer::lock_holder(box.home));
    CHECK(look(*first) && driver->escape && computer::lock_holder(box.home)->session == "first");
    // Taken over once more, the first one ends: the other apps stay hidden, and Esc stops the second one only.
    driver->restored = false;
    CHECK(look(*second));
    first->finish();
    CHECK(driver->escape && !driver->restored && computer::lock_holder(box.home)->session == "second");
    if (driver->escape) driver->escape();
    CHECK(stopped == std::vector<std::string>{"second"});
    second->finish();
    CHECK(!driver->escape && driver->restored && !computer::lock_holder(box.home));
}

namespace {

/// An X display of its own, so that no key is ever pressed on the screen the tests were started from.
struct PrivateDisplay {
    pid_t server = -1;
    std::string name;  ///< ":7", or empty where there is no Xvfb.
    PrivateDisplay() {
        int number[2];
        CHECK(pipe(number) == 0);
        const std::string fd = std::to_string(number[1]);
        server = fork();
        if (server == 0) {
            const int quiet = open("/dev/null", O_WRONLY);
            dup2(quiet, 1);
            dup2(quiet, 2);
            execlp("Xvfb", "Xvfb", "-displayfd", fd.c_str(), "-screen", "0", "640x480x24", "-nolisten", "tcp", static_cast<char*>(nullptr));
            _exit(1);
        }
        close(number[1]);
        char text[16] = {};
        if (read(number[0], text, sizeof text - 1) > 0) name = ":" + trim(text);
        close(number[0]);
    }
    ~PrivateDisplay() {
        ::kill(server, SIGTERM);
        waitpid(server, nullptr, 0);
    }
};

/// A program on that display. It is told what to do and answers with a letter each.
struct OnScreen {
    pid_t child = -1;
    int orders[2], answers[2];
    OnScreen(const PrivateDisplay& display, const std::vector<std::string>& program) {
        CHECK(pipe2(orders, O_CLOEXEC) == 0 && pipe2(answers, O_CLOEXEC) == 0);
        const std::string on = "DISPLAY=" + display.name;
        std::vector<const char*> words = {"env", "-u", "WAYLAND_DISPLAY", "XDG_SESSION_TYPE=x11", on.c_str()};
        for (const std::string& word : program) words.push_back(word.c_str());
        words.push_back(nullptr);
        child = fork();
        if (child != 0) return;
        dup2(orders[0], 0);
        dup2(answers[1], 1);
        execvp("env", const_cast<char* const*>(words.data()));
        _exit(1);
    }
    /// The next thing it says within `ms`, or 0.
    char hear(int ms) {
        pollfd wait{answers[0], POLLIN, 0};
        char word = 0;
        return ::poll(&wait, 1, ms) == 1 && read(answers[0], &word, 1) == 1 ? word : 0;
    }
    bool tell(char order) { return write(orders[1], &order, 1) == 1 && hear(5000) == '.'; }
    void end() {
        if (child > 0) { ::kill(child, SIGKILL); waitpid(child, nullptr, 0); }
        child = -1;
    }
    ~OnScreen() {
        end();
        for (const int fd : {orders[0], orders[1], answers[0], answers[1]}) close(fd);
    }
};

/// This program once more, as a mason: `mason-tests --on-screen HOME SESSION`. It says when Esc reaches it.
std::optional<int> maybe_on_screen(int argc, char** argv) {
    if (argc != 4 || std::string(argv[1]) != "--on-screen") return std::nullopt;
    const fs::path home = argv[2];
    const std::string session = argv[3];
    const auto answer = [](char word) { if (write(1, &word, 1) != 1) _exit(1); };
    const std::shared_ptr<computer::Driver> driver = computer::system();
    if (!driver) { answer('-'); return 0; }  // built without X11
    if (!driver->unavailable().empty()) return 1;
    driver->set_home(home);
    answer('+');
    for (char order = 0; read(0, &order, 1) == 1;) {
        if (order == 'u') {  // use the computer
            computer::take_lock(home, session, true);
            driver->watch_escape([answer] { answer('!'); });
        } else {  // press Esc, as the user does
            driver->key("Escape", true);
            driver->key("Escape", false);
        }
        answer('.');
    }
    return 0;
}

/// A desktop that switches windows with Alt+Esc, as most of them do, and an app in front that says when Esc reaches it.
constexpr const char* kDesktop = R"(
import ctypes
x = ctypes.CDLL("libX11.so.6")
display, number, whole = ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int
x.XOpenDisplay.restype, x.XDefaultRootWindow.restype, x.XCreateSimpleWindow.restype = display, number, number
x.XDefaultRootWindow.argtypes, x.XKeysymToKeycode.argtypes, x.XSync.argtypes = [display], [display, number], [display, whole]
x.XGrabKey.argtypes = [display, whole, ctypes.c_uint, number, whole, whole, whole]
x.XCreateSimpleWindow.argtypes = [display, number, whole, whole, ctypes.c_uint, ctypes.c_uint, ctypes.c_uint, number, number]
x.XSelectInput.argtypes, x.XMapWindow.argtypes = [display, number, ctypes.c_long], [display, number]
x.XSetInputFocus.argtypes, x.XNextEvent.argtypes = [display, number, whole, number], [display, display]
here = x.XOpenDisplay(None)
root = x.XDefaultRootWindow(here)
x.XGrabKey(here, x.XKeysymToKeycode(here, 0xff1b), 8, root, 1, 1, 1)
app = x.XCreateSimpleWindow(here, root, 0, 0, 200, 100, 0, 0, 0)
x.XSelectInput(here, app, 1 | 1 << 15)
x.XMapWindow(here, app)
event = (number * 24)()
while True:
    x.XNextEvent(here, event)
    kind = ctypes.cast(event, ctypes.POINTER(whole))[0]
    if kind == 12:
        x.XSetInputFocus(here, app, 1, 0)
        x.XSync(here, 0)
        print("+", end="", flush=True)
    if kind == 2:
        print("!", end="", flush=True)
)";

}  // namespace

static void test_escape_goes_with_the_computer() {
    // X gives a key to one program only: Esc has to stop the session that uses the computer, not one it was taken from.
    PrivateDisplay display;
    if (display.name.empty()) return;
    Sandbox box;
    const std::string self = fs::read_symlink("/proc/self/exe").string();
    const auto mason = [&](const std::string& session) { return std::vector<std::string>{self, "--on-screen", box.home.string(), session}; };
    OnScreen desktop(display, {"python3", "-c", kDesktop}), first(display, mason("first")), second(display, mason("second")), user(display, mason("no session"));
    const char ready = first.hear(5000);
    if (ready == '-') return;
    CHECK(ready == '+' && second.hear(5000) == '+' && user.hear(5000) == '+' && desktop.hear(5000) == '+');
    // Nobody uses the computer: Esc is the app's. Then it stops the session that does, and the app doesn't get it.
    CHECK(user.tell('p') && desktop.hear(2000) == '!');
    CHECK(first.tell('u') && user.tell('p') && first.hear(2000) == '!' && desktop.hear(300) == 0);
    // The Esc that Mason presses is for the app, and stops nothing. The next one of the user does.
    CHECK(first.tell('p') && desktop.hear(2000) == '!' && first.hear(700) == 0);
    CHECK(user.tell('p') && first.hear(2000) == '!');
    // Taken over, and given back by a program that is gone.
    CHECK(second.tell('u') && user.tell('p') && second.hear(2000) == '!' && first.hear(300) == 0);
    second.end();
    std::this_thread::sleep_for(std::chrono::milliseconds(500));
    CHECK(user.tell('p') && first.hear(2000) == '!');
}
