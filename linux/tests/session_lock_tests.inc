// A session is open in one program at a time (docs/design/review-fixes.md §14). Another program is a child process here
// that locks a session's file the way mason does.
#include <sys/file.h>

#include "open_sessions.hpp"
#include "session_lock.hpp"

namespace {

fs::path lock_of(const SessionStore& store, const std::string& id) { return store.folder() / (id + ".lock"); }

/// Another mason that has a session open, until it ends or is killed.
struct OtherMason {
    pid_t child = -1;
    explicit OtherMason(const fs::path& lock) {
        const std::string path = lock.string();
        int ready[2];
        CHECK(pipe(ready) == 0);
        child = fork();
        if (child == 0) {
            const int fd = open(path.c_str(), O_RDWR | O_CREAT, 0600);
            const char result = fd >= 0 && flock(fd, LOCK_EX | LOCK_NB) == 0 ? 'y' : 'n';
            if (write(ready[1], &result, 1) != 1) _exit(1);
            while (true) pause();
        }
        char result = 0;
        CHECK(read(ready[0], &result, 1) == 1 && result == 'y');
        close(ready[0]);
        close(ready[1]);
    }
    /// It ends without a chance to tidy up.
    void crash() {
        if (child > 0) { ::kill(child, SIGKILL); waitpid(child, nullptr, 0); }
        child = -1;
    }
    ~OtherMason() { crash(); }
};

/// What the other program saved: the session's file with one more request in it.
void add_request_there(const SessionStore& store, const std::string& id, const std::string& request) {
    const fs::path file = store.folder() / (id + ".json");
    json saved = json::parse(read_file(file));
    saved["turns"].push_back({{"id", new_id()}, {"request", request}, {"answer", "Done there."}});
    saved["messages"].push_back({{"role", "user"}, {"content", request}});
    write_file_atomic(file, saved.dump());
}

Session with_request(SessionStore& store, const std::string& folder, const std::string& title, const std::string& request) {
    Session session = store.create(folder);
    session.title = title;
    Turn turn;
    turn.request = request;
    session.turns.push_back(turn);
    session.messages.push_back({"user", request, {}, "", {}});
    store.save(session);
    return session;
}

std::string error_of(const std::function<void()>& work) {
    try { work(); } catch (const std::exception& error) { return error.what(); }
    return "";
}

}  // namespace

static void test_session_lock() {
    Sandbox box;
    SessionStore store(box.home);
    Session session = with_request(store, box.project.string(), "The cart", "Fix the cart");
    CHECK(store.has(session.id) && !store.elsewhere(session.id));  // saved here, so it is open here
    CHECK(store.leave() == std::vector<std::string>{session.id} && !store.has(session.id));
    CHECK(!fs::exists(lock_of(store, session.id)));
    const std::string sentence = "That session is open in another mason. Close it there, or start a new one with mason.";
    {
        OtherMason other(lock_of(store, session.id));
        CHECK(store.elsewhere(session.id) && !store.take(session.id));
        add_request_there(store, session.id, "Asked there");
        // Nothing here can write over what the other program saved, or delete it.
        const std::string there = read_file(store.folder() / (session.id + ".json"));
        session.title = "Changed here";
        CHECK(error_of([&] { store.save(session); }) == sentence);
        CHECK(error_of([&] { store.remove(session.id); }) == sentence);
        CHECK(error_of([&] { (void)store.open(session.id); }) == sentence);
        SessionStore::flush();
        CHECK(read_file(store.folder() / (session.id + ".json")) == there);
        // It can still be read.
        CHECK(store.reload(session.id) && store.reload(session.id)->turns.size() == 2);
        // However that program ends, the session is free after it.
        other.crash();
        CHECK(!store.elsewhere(session.id));
        const std::optional<Session> opened = store.open(session.id);
        CHECK(opened && opened->turns.size() == 2 && opened->title == "The cart" && store.has(session.id));
    }
    // Programs started here don't keep a session open: neither after it was left, nor after Mason itself went away.
    const int server = shell::spawn_owned({"/bin/sh", "-c", "sleep 60"}, box.base / "server.log");
    store.leave();
    { OtherMason other(lock_of(store, session.id)); }
    CHECK(!store.elsewhere(session.id));
    shell::stop_owned(server);
    int ready[2];
    CHECK(pipe(ready) == 0);
    const pid_t mason = fork();
    if (mason == 0) {
        const bool taken = session_lock::take(lock_of(store, session.id));
        const int started = shell::spawn_owned({"/bin/sh", "-c", "sleep 60"}, box.base / "second.log");
        std::this_thread::sleep_for(std::chrono::milliseconds(150));
        const char result = taken && started > 0 ? 'y' : 'n';
        if (write(ready[1], &result, 1) != 1) _exit(1);
        while (true) pause();
    }
    char result = 0;
    CHECK(read(ready[0], &result, 1) == 1 && result == 'y');
    close(ready[0]);
    close(ready[1]);
    CHECK(store.elsewhere(session.id));
    ::kill(mason, SIGKILL);
    waitpid(mason, nullptr, 0);
    CHECK(store.take(session.id));
    // The same folder by another path is still this program.
    fs::create_directory_symlink(box.home, box.base / "linked");
    SessionStore linked(box.base / "linked");
    CHECK(linked.take(session.id) && !linked.elsewhere(session.id));
}

/// While Mason Agent works in the session /design open handed over, a command that changes it or the project is refused
/// before it does anything. What only shows something, or goes on in another session, is not.
static void test_commands_that_leave_a_session_alone() {
    std::vector<std::string> wrong;
    for (const char* typed : {"/undo", "/redo", "/UNDO", "/rewind", "/rewind 1", "/rewind 1 files", "\x1b\x1b", "/changes undo calc.py", "/changes keep all", "/changes commit on", "/fork 1 files",
                              "/ask", "/build", "/read", "/auto", "/permission auto", "/access full", "/access internet off", "/network off", "/thinking high", "/compact", "/compact auto off",
                              "/agent reviewer", "/agent new reviewer", "/commands new tidy", "/skills new tidy", "/tools add skill tidy", "/comment calc.py:1 Why?", "/milestone check 1", "/review changes",
                              "/queue", "/continue", "/skill tidy Go on.", "/bg apply 1", "/experiment apply try calc.py all", "/deliver draft main all Fix it", "/deliver feedback send", "/export copy.json",
                              "/design new", "/design open home", "/design fix home", "/design restore home 2", "/design name home 1 The first", "/design system", "/design variants home 3",
                              "/one-of-the-projects-own", "Go on.", ""}) {
        if (session_lock::leaves_alone(typed)) wrong.push_back(typed);
    }
    for (const char* typed : {"/help", "/exit", "/status", "/diff", "/diff calc.py", "/files show calc.py", "/sessions", "/resume 2", "/new", "/new Go on.", "/import copy.json", "/fork", "/fork 1",
                              "/access", "/permission", "/changes", "/network", "/network computer off", "/thinking", "/agent", "/commands", "/comment", "/comment help", "/milestone", "/design", "/design list",
                              "/design history home", "/design export home png", "/skills", "/skills show tidy", "/tools", "/tools off web", "/bg", "/bg Tidy up", "/bg open 1", "/experiment diff try", "/deliver review main",
                              "/rules", "/models", "/model 2", "/theme", "/steps 20"}) {
        if (!session_lock::leaves_alone(typed)) wrong.push_back(typed);
    }
    if (!wrong.empty()) std::cerr << "  taken for the other kind: " << join(wrong, " · ") << "\n";
    CHECK(wrong.empty());
}

static void test_session_newest_free() {
    Sandbox box;
    const std::string folder = Workspace(box.project.string()).root();
    std::string used_first, used_last, waiting;
    {
        SessionStore store(box.home);
        used_first = with_request(store, folder, "The first", "First").id;
        std::this_thread::sleep_for(std::chrono::milliseconds(1100));  // saved times are whole seconds
        used_last = with_request(store, folder, "The second", "Second").id;
        std::this_thread::sleep_for(std::chrono::milliseconds(1100));
        waiting = store.create(folder).id;
        store.leave();
    }
    std::vector<std::string> skipped;
    {
        // Alone: the unused session, and with --resume the one used last.
        SessionStore store(box.home);
        CHECK(store.open_newest(folder, false, skipped)->id == waiting && store.open_newest(folder, true, skipped)->id == used_last && skipped.empty());
        CHECK(session_lock::skipped(skipped).empty());
        store.leave();
    }
    {
        // A second mason in the folder starts a new session, and --resume takes the one before.
        SessionStore store(box.home);
        OtherMason first(lock_of(store, waiting)), second(lock_of(store, used_last));
        CHECK(!store.open_newest(folder, false, skipped));
        skipped.clear();
        const std::optional<Session> resumed = store.open_newest(folder, true, skipped);
        CHECK(resumed && resumed->id == used_first && resumed->turns.size() == 1 && skipped == std::vector<std::string>{"The second"});
        CHECK(session_lock::skipped(skipped) == "“The second” is open in another mason. This is the newest session that is free.");
        CHECK(session_lock::skipped({"a", "b"}) == "2 newer sessions are open in another mason. This is the newest one that is free.");
        store.leave();
        OtherMason third(lock_of(store, used_first));
        skipped.clear();
        CHECK(!store.open_newest(folder, true, skipped) && skipped.size() == 2);
    }
    {
        // Used by another mason since the list was read: it is no longer an unused one.
        SessionStore store(box.home);
        add_request_there(store, waiting, "Asked there");
        CHECK(!store.open_newest(folder, false, skipped) && !store.has(waiting));
        // A background run that ended before its first request is not taken for a new session.
        Session run = store.create(folder);
        run.title = "Background: tidy up";
        store.save(run);
        CHECK(!store.open_newest(folder, false, skipped));
    }
    {
        // A run going on elsewhere is not shown as interrupted; one whose program is gone is.
        SessionStore before(box.home);
        Session session = *before.open(used_first);
        session.state = "Running";
        before.save(session);
        before.leave();
        SessionStore store(box.home);
        const auto state = [&](const SessionStore& in) {
            for (const Session& item : in.listing()) if (item.id == used_first) return item.state;
            return std::string();
        };
        CHECK(state(store) == "Interrupted");
        OtherMason other(lock_of(store, used_first));
        SessionStore during(box.home);
        CHECK(state(during) == "Running" && during.load(used_first)->state == "Running");
        other.crash();
        CHECK(during.open(used_first)->state == "Interrupted");
    }
}

static void test_session_window() {
    Sandbox box;
    SessionStore store(box.home);
    const std::string a = with_request(store, box.project.string(), "A", "One").id, b = with_request(store, box.project.string(), "B", "Two").id, c = with_request(store, box.project.string(), "C", "Three").id;
    store.leave();
    OpenSessions window(store);
    CHECK(!window.show(a, "").elsewhere && store.has(a));
    // Another one in view: the first is free, unless a request runs in it.
    CHECK(!window.show(b, "").elsewhere && store.has(b) && !store.has(a));
    window.show(c, b);
    CHECK(store.has(c) && store.has(b));
    window.show(c, "");
    CHECK(store.has(c) && !store.has(b));
    {
        // Open in a terminal: shown for reading, as it goes.
        OtherMason other(lock_of(store, a));
        OpenSessions::View view = window.show(a, "");
        CHECK(view.elsewhere && !store.has(a) && !store.has(c));
        std::optional<Session> changed;
        CHECK(!window.claim(a, changed));
        add_request_there(store, a, "Asked there");
        view = window.show(a, "");
        CHECK(view.elsewhere && view.changed && view.changed->turns.size() == 2);
        CHECK(!window.show(a, "").changed);  // read once
        add_request_there(store, a, "And more");
        other.crash();
        // It ended: the session opens here with what was done there.
        view = window.show(a, "");
        CHECK(!view.elsewhere && view.changed && view.changed->turns.size() == 3 && store.has(a));
    }
    // Coming back to a session that nobody else touched reads nothing again.
    window.show(b, "");
    CHECK(!window.show(a, "").changed);
    // One that a terminal handed over: free while nothing is done in it here, and read again when the terminal went on.
    window.share(c);
    CHECK(!window.show(c, "").elsewhere && !store.has(c));
    std::optional<Session> changed;
    CHECK(window.claim(c, changed) && store.has(c));
    window.show(c, "");
    CHECK(!store.has(c));
    {
        OtherMason other(lock_of(store, c));
        add_request_there(store, c, "From the terminal");
        const OpenSessions::View view = window.show(c, "");
        CHECK(view.elsewhere && view.changed && view.changed->turns.size() == 2 && !window.claim(c, changed));
    }
    add_request_there(store, c, "Once more");
    changed.reset();
    CHECK(window.claim(c, changed) && changed && changed->turns.size() == 3);
}

static void test_session_named_elsewhere() {
    Sandbox box;
    const fs::path profile = box.base / "runs";
    const std::string root = Workspace(box.project.string()).root();
    std::string id;
    {
        SessionStore store(profile);
        id = with_request(store, root, "The cart", "Fix the cart").id;
        store.leave();
    }
    ScriptedModel model;
    model.replies = {say("Hello.")};
    std::vector<json> events;
    const auto collect = [&](const std::string& line) { events.push_back(json::parse(line)); };
    const std::vector<std::string> arguments = {"exec", "--workspace", root, "--prompt", "Go on", "--profile", profile.string(), "--resume", id};
    {
        OtherMason other(profile / "sessions" / (id + ".lock"));
        CHECK(script::run(arguments, collect, &model) == 1);
        CHECK(!events.empty() && events.back()["data"]["message"] == "That session is open in another mason. Close it there, or start a new one with mason.");
    }
    CHECK(script::run(arguments, collect, &model) == 0);
    // A hand-off to Mason Agent leaves the session, so the app can work in it.
    SessionStore store(box.home);
    Session session = with_request(store, root, "The page", "Draw a page");
    const fs::path app = box.base / "mason-agent";
    std::ofstream(app) << "#!/bin/sh\nexit 0\n";
    fs::permissions(app, fs::perms::owner_all);
    setenv("MASON_AGENT", app.c_str(), 1);
    design::hand_off(store, session, "");
    unsetenv("MASON_AGENT");
    CHECK(!store.has(session.id) && !store.elsewhere(session.id));
}
