// What /bg makes of what was typed, and how several runs are answered at once (docs/design/review-fixes.md §25, Terminal).
// The cases are those of the Windows checks. No model and no worker: the runs are records in a folder of their own.
#include "background_command.hpp"

void test_bg_words() {
    const auto read = [](const std::string& typed) { return background::read_bg_command(typed, 3); };
    const auto refused = [](const std::string& typed, size_t runs = 3) {
        try {
            return "read as " + background::read_bg_command(typed, runs).verb;
        } catch (const Error& error) {
            return std::string(error.what());
        }
    };
    const auto about = [&](const std::string& typed, const std::string& verb, const std::vector<int>& numbers) { return refused(typed) == "read as " + verb && read(typed).numbers == numbers; };

    CHECK(about("allow 1 2", "allow", {1, 2}) && about("deny 2", "deny", {2}) && about("Stop 1 3", "stop", {1, 3}) && about("discard 2 1", "discard", {2, 1}) && about("open 3", "open", {3}) && about("apply 1", "apply", {1}));
    for (const char* typed : {"allow 1, 2", "allow 1,2", "allow #1 #2", "allow 1 and 2", "allow runs 1 & 2", "allow 1 2 1", " allow\t1\n2 ", "allow　1　2"}) CHECK(about(typed, "allow", {1, 2}));
    CHECK(about("", "list", {}) && about("  ", "list", {}) && about("list", "list", {}) && about("help", "help", {}) && about("--help", "help", {}));

    // A request may begin with a command's word.
    for (const char* typed : {"stop the flicker in the header", "allow 3 retries in the downloader", "open the settings when the gear is clicked", "apply the new colours", "list the todo comments", "help me with the login page",
                              "discard unused imports", "pick a better name for the project", "Add a footer", "fix 123", "修复登录页面的错误", "stop 服务器", "stop\nthe flicker"}) {
        CHECK(about(typed, "start", {}) && read(typed).request == typed && !read(typed).doubtful && read(typed).git.empty());
    }
    for (const char* here : {"--here  stop the flicker", "--same-folder stop the flicker"}) CHECK(about(here, "start", {}) && read(here).git == "here" && read(here).request == "stop the flicker" && !read(here).doubtful);
    CHECK(about("--init status", "start", {}) && read("--init status").git == "init" && read("--init status").request == "status");
    // A word that is no command is started only after asking.
    for (const char* typed : {"status", "cancel 1", "show 2", "remove 1 2"}) CHECK(about(typed, "start", {}) && read(typed).doubtful && read(typed).request == typed);

    // A command without a run's number says what is missing, and starts nothing.
    for (const std::string typed : {"stop", "allow", "open", "apply", "discard", "stop all", "stop run", "allow 1-3", "allow 1–3", "allow 1، 2", "allow ١ ٢", "allow 1 \xff", "allow 1 yes", "discard yes", "apply all"}) {
        CHECK(refused(typed) == "Choose a run by its number, for example /bg " + typed.substr(0, typed.find(' ')) + " 1. /bg lists them.");
    }
    CHECK(refused("allow 4") == "Choose a run from 1 to 3. /bg lists them." && starts_with(refused("allow 1 0"), "Choose a run from 1 to 3") && refused("stop 1", 0) == "No background runs in this project. /bg REQUEST starts one.");
    CHECK(refused("open 1 2") == "One run at a time: /bg open 1." && about("open 1 1", "open", {1}));
    CHECK(starts_with(refused("--worktree fix it"), "--worktree is not an option of /bg.\n/bg ") && refused("--here") == "Write the request after --here.");
    CHECK(about("pick 1 2", "pick", {1, 2}) && about("pick 1 1", "pick", {1, 1}) && refused("pick 1") == "Write the run and then the choice, for example /bg pick 1 2." && refused("pick 9 1") == "Choose a run from 1 to 3. /bg lists them.");

    // On Linux the files follow the run's number, and "yes" the runs to discard. Two runs are not taken for a run and a file.
    CHECK(about("apply 2 1", "apply", {2}) && read("apply 2 1").files == "1" && read("apply #1 1, 3").files == "1, 3" && read("apply run 1 all").files == "all" && read("apply 1").files.empty());
    for (const char* typed : {"apply 2,1", "apply 2, 1", "apply runs 2 1"}) CHECK(refused(typed) == "One run at a time: /bg apply 2.");
    CHECK(about("discard 1 2 yes", "discard", {1, 2}) && read("discard 1 2 yes").sure && read("discard 1 confirm").sure && !read("discard 1").sure);
}

void test_bg_runs() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    const ModelEndpoint endpoint{"http://127.0.0.1:1", "m", ""};
    const auto bg = [&](const std::string& typed) { return background::bg_command(typed, workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home); };
    const auto refused = [&](const std::string& typed) {
        try {
            return "said " + bg(typed);
        } catch (const Error& error) {
            return std::string(error.what());
        }
    };
    const auto record = [&](const std::string& id) { return box.home / "background-tasks" / id; };
    long long made = 0;
    const auto waits = [&](const std::string& id, const std::string& request, const std::string& question, const std::vector<std::string>& choices = {}) {
        fs::create_directories(record(id));
        write_file_atomic(record(id) / "request.json", json{{"id", id}, {"workspace", workspace.root()}, {"prompt", request}, {"createdMs", ++made}}.dump());
        write_file_atomic(record(id) / "status.json", json{{"state", background::kNeedsOk}, {"pid", static_cast<int>(getpid())}, {"started", 1}, {"approval", {{"id", "q1"}, {"tool", "run_command"}, {"title", question}, {"choices", choices}}}}.dump());
    };
    const auto ends = [&](const std::string& id) { write_file_atomic(record(id) / "status.json", json{{"state", background::kDone}, {"started", 1}}.dump()); };
    const auto answer = [&](const std::string& id) -> std::string {
        if (!fs::exists(record(id) / "decision.json")) return "none";
        const json given = json::parse(read_file(record(id) / "decision.json"));
        return given.value("decision", "") + (given.contains("choice") ? " " + std::to_string(given.value("choice", -1)) : "");
    };

    // Runs that wait for an OK, newest first as /bg lists them.
    waits("aaaaaaa3", "Third", "make third");
    waits("aaaaaaa2", "Second", "make second");
    waits("aaaaaaa1", "First", "make first");
    CHECK(refused("allow 1 2") == "said Run 1 · Allowed: make first\nRun 2 · Allowed: make second");
    CHECK(answer("aaaaaaa1") == "allow" && answer("aaaaaaa2") == "allow" && answer("aaaaaaa3") == "none");
    CHECK(refused("deny 3") == "said Denied: make third" && answer("aaaaaaa3") == "deny");

    // An OK does not answer a question with choices, and then nothing is answered.
    ends("aaaaaaa1");
    waits("bbbbbbb4", "Fourth", "Which copy?", {"Use the cache", "Download again", "Keep it as it is"});
    waits("bbbbbbb5", "Fifth", "make fifth");
    CHECK(refused("allow 1 2") == "Which copy? Pick one: 1) Use the cache  2) Download again  3) Keep it as it is. For example /bg pick 2 1.");
    CHECK(answer("bbbbbbb5") == "none" && answer("bbbbbbb4") == "none");
    // The list says how each run is answered.
    const std::string listed = bg("");
    CHECK(listed.find("\n   /bg allow 1 or /bg deny 1\n") != std::string::npos && listed.find("\n   /bg pick 2 1 (Use the cache) · /bg pick 2 2 (Download again) · /bg pick 2 3 (Keep it as it is)\n") != std::string::npos);
    CHECK(refused("pick 1 1") == "Run 1 asks for a yes or no: /bg allow 1 or /bg deny 1." && starts_with(refused("pick 2 4"), "Which copy? Pick one:"));
    CHECK(answer("bbbbbbb5") == "none" && answer("bbbbbbb4") == "none");
    CHECK(refused("pick 2 2") == "said Download again: Which copy?" && answer("bbbbbbb4") == "allow 1");
    CHECK(refused("deny 2") == "said Keep it as it is: Which copy?" && answer("bbbbbbb4") == "deny 2");
    // A run that waits for nothing is named, and the others are answered.
    CHECK(refused("allow 1 3") == "said Run 1 · Allowed: make fifth\nRun 3 is not waiting for an OK." && answer("bbbbbbb5") == "allow");
    CHECK(refused("allow 3") == "Run 3 is not waiting for an OK." && refused("pick 3 1") == "Run 3 is not waiting for an OK.");
    waits("bbbbbbb4", "Fourth", step_out::kInternetTitle, {step_out::kAllowInternet, step_out::kRunOutside, step_out::kKeepBlocked});
    CHECK(starts_with(refused("allow 1"), "This needs the internet. Pick one: 1) Allow internet for this project  2) "));

    // Nothing is started by a command that is not whole, or by a word that may be one; a request that begins with a command's word is.
    background::remember_here(workspace, box.home);
    const auto count = [&] { return background::all(&workspace, box.home).size(); };
    CHECK(count() == 5);
    for (const char* typed : {"stop", "allow", "open the", "--worktree fix it", "cancel 1"}) refused(typed);
    CHECK(refused("status") == "There is no /bg status. Nothing was started. /bg help lists the commands.");
    CHECK(count() == 6 && background::all(&workspace, box.home).at(0).first.prompt == "open the");

    // 1 "open the", 2 Fourth, 3 Fifth, 4 First, 5 Second, 6 Third.
    CHECK(refused("stop 2, 3") == "said Asked Fourth to stop.\nAsked Fifth to stop." && fs::exists(record("bbbbbbb4") / "cancel") && fs::exists(record("bbbbbbb5") / "cancel") && !fs::exists(record("aaaaaaa2") / "cancel"));
    CHECK(refused("discard 2 4") == "said Run 2 is still going. Stop it first with /bg stop 2.\nRemoved First from the list. It worked in the project folder, so its changes stay.");
    CHECK(background::discarded("aaaaaaa1", box.home) && !background::discarded("bbbbbbb4", box.home) && starts_with(refused("discard 2 3 yes"), "Run 2 is still going. Stop it first with /bg stop 2.\nRun 3 "));

    // The older /task answers one run.
    const auto task = [&](const std::string& typed) { return background::command(typed, workspace, endpoint, false, "/bin/true", box.home); };
    fs::remove(record("aaaaaaa3") / "decision.json");
    std::string said;
    try { said = task("allow aaaaaaa3 aaaaaaa2"); } catch (const Error& error) { said = error.what(); }
    CHECK(said == "Answer one task at a time: /task allow aaaaaaa3." && answer("aaaaaaa3") == "none" && task("allow aaaaaaa3") == "Allowed: make third");

    // One record that can't be read hides none of the others.
    write_file_atomic(record("bbbbbbb5") / "request.json", "{ \"id\": ");
    write_file_atomic(record("bbbbbbb4") / "status.json", "");
    write_file_atomic(record("aaaaaaa2") / "request.json", json{{"id", "aaaaaaa2"}, {"workspace", workspace.root()}, {"prompt", 7}}.dump());
    const std::string left = refused("");
    CHECK(left.find("  ·  First\n") != std::string::npos && left.find("3  Needs your OK · make third  ·  Third\n") != std::string::npos && left.find("Fourth") == std::string::npos);
}
