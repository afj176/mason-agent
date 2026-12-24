// docs/design/review-fixes.md §4: a command in the sandbox can't write the files that tell Git where to look or what to
// run. Git reads them outside the sandbox too, so what a command put there would run without it. Real repositories, and
// where the sandbox is available, real commands in it.
#include "sandbox_git.hpp"

namespace {

/// A project with a repository of its own, a worktree of it beside it, a submodule, a repository of another project
/// inside it, and one in a folder it ignores.
struct GitArea {
    fs::path base = fs::path(home_dir()) / ("mason-git-" + new_id().substr(0, 10));
    std::string project = (base / "project").string();
    GitArea() {
        fs::create_directories(base / "other");
        fs::create_directories(project);
        CHECK(outside("git init -q . && echo a > a.txt && git add . && git commit -qm other", (base / "other").string()).exit_code == 0);
        const CommandResult made = outside(
            "git init -q . && printf 'ignored/\\n' > .gitignore && echo one > a.txt && git add . && git commit -qm start"
            " && git -c protocol.file.allow=always submodule --quiet add ../other lib/sub && git commit -qm sub"
            " && git clone -q ../other tools/nested && mkdir ignored && git clone -q ../other ignored/build && git worktree add -q ../beside -b beside",
            project);
        CHECK(made.exit_code == 0);
        if (made.exit_code != 0) std::cerr << "  " << made.output << "\n";
    }
    ~GitArea() {
        std::error_code ignored;
        fs::remove_all(base, ignored);
    }
    /// Outside the sandbox, as the user's own Git runs.
    static CommandResult outside(const std::string& command, const std::string& folder) {
        return shell::run("export GIT_AUTHOR_NAME=t GIT_AUTHOR_EMAIL=t@t.invalid GIT_COMMITTER_NAME=t GIT_COMMITTER_EMAIL=t@t.invalid; " + command, Workspace(folder), false, 60);
    }
};

bool listed(const std::vector<std::string>& list, const std::string& path) { return std::find(list.begin(), list.end(), path) != list.end(); }

}  // namespace

static void test_sandbox_git_files() {
    GitArea area;
    const std::string own = area.project + "/.git";
    const sandbox::GitFiles git = sandbox::git_files(area.project);
    for (const std::string& file : {own + "/config", own + "/config.worktree", own + "/commondir", own + "/hooks",
                                    // the worktrees whose Git data is in it
                                    own + "/worktrees/beside/config.worktree", own + "/worktrees/beside/commondir",
                                    // a submodule: its .git is a file, its data is in the project's own
                                    area.project + "/lib/sub/.git", own + "/modules/lib/sub/config", own + "/modules/lib/sub/commondir", own + "/modules/lib/sub/hooks",
                                    // a repository inside it
                                    area.project + "/tools/nested/.git/config", area.project + "/tools/nested/.git/config.worktree"}) {
        CHECK(listed(git.files, file));
        if (!listed(git.files, file)) std::cerr << "  not protected: " << file << "\n";
    }
    for (const std::string& folder : {own, own + "/worktrees", own + "/worktrees/beside", own + "/modules", own + "/modules/lib", own + "/modules/lib/sub", area.project + "/tools/nested/.git"}) CHECK(listed(git.folders, folder));
    // The project's own folders can be moved and removed as before, and what it ignores is left alone.
    CHECK(!listed(git.folders, area.project) && !listed(git.folders, area.project + "/lib") && !listed(git.folders, area.project + "/lib/sub") && !listed(git.folders, area.project + "/tools/nested"));
    CHECK(std::none_of(git.files.begin(), git.files.end(), [&](const std::string& file) { return has(file, "/ignored/"); }));
    CHECK(std::is_sorted(git.folders.begin(), git.folders.end()));  // the outer mount comes first
    // Nothing outside the project is named, whatever a .git file says: naming a file would show it in the sandbox.
    const sandbox::GitFiles beside = sandbox::git_files((area.base / "beside").string());
    CHECK(beside.files == std::vector<std::string>{(area.base / "beside/.git").string()} && beside.folders.empty());
    const fs::path plain = area.base / "plain";
    fs::create_directories(plain);
    CHECK(sandbox::git_files(plain.string()).files == std::vector<std::string>{(plain / ".git").string()});  // no repository can be started
    std::ofstream(plain / ".git") << "gitdir: " << home_dir() << "/.kube\n";
    CHECK(sandbox::git_files(plain.string()).files == std::vector<std::string>{(plain / ".git").string()});
    // Git data in a folder the user allowed is kept too, and a folder the project keeps it in under another name.
    CHECK(listed(sandbox::git_files((area.base / "beside").string(), {area.base.string()}).files, own + "/config"));
    std::ofstream(plain / ".git") << "gitdir: data\n";
    CHECK(listed(sandbox::git_files(plain.string()).files, (plain / "data").string()));
    fs::create_directories(plain / "data");
    CHECK(listed(sandbox::git_files(plain.string()).files, (plain / "data/config").string()) && listed(sandbox::git_files(plain.string()).folders, (plain / "data").string()));
    // Files that make no sense, and one that would never end.
    std::ofstream(plain / ".git") << "nonsense";
    CHECK(sandbox::git_files(plain.string()).files == std::vector<std::string>{(plain / ".git").string()});
    fs::remove(plain / ".git");
    ::mkfifo((plain / ".git").c_str(), 0600);
    CHECK(sandbox::git_files(plain.string()).files == std::vector<std::string>{(plain / ".git").string()});

    CHECK(sandbox::git_refused("mv: cannot move '.git' to 'old': Device or resource busy") && sandbox::git_refused("sh: 1: cannot create .git/commondir: Read-only file system"));
    CHECK(sandbox::git_refused("fatal: cannot mkdir " + area.project + "/.git: Read-only file system") && !sandbox::git_refused("cp: .github/x: Read-only file system"));
    CHECK(!sandbox::git_refused("fatal: Unable to create '/p/.git/index.lock': File exists.") && !sandbox::git_refused("cat: .git/x: Permission denied"));
}

static void test_sandbox_git_commands() {
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: only the list was checked)\n";
        return;
    }
    GitArea area;
    const std::string own = area.project + "/.git", marker = (area.base / "ran-outside").string();
    const auto ran = [&](const std::string& command, const std::string& folder) { return shell::run("export GIT_AUTHOR_NAME=t GIT_AUTHOR_EMAIL=t@t.invalid GIT_COMMITTER_NAME=t GIT_COMMITTER_EMAIL=t@t.invalid; " + command, Workspace(folder), true, 60); };
    const auto here = [&](const std::string& command) { return ran(command, area.project); };
    const auto content = [](const std::string& path) { return fs::exists(path) ? read_file(path) : std::string("(none)"); };

    // Ordinary work goes on: the project's own repository, one inside it, a submodule, and the worktree beside it.
    for (const std::string& folder : {area.project, area.project + "/tools/nested", area.project + "/lib/sub"}) {
        const std::string into = "cd '" + folder + "' && ";
        const CommandResult work = here(into +
            "echo two >> a.txt && git add a.txt && git commit -qm two && echo three >> a.txt && git stash -q && git stash list && git stash pop -q && git checkout -q -- a.txt && git status --short"
            " && git worktree list && git switch -q -c topic && git commit -q --allow-empty -m topic && git switch -q - && git merge -q --no-edit topic && git tag v1 && git gc -q && git log --oneline -3");
        CHECK(work.exit_code == 0 && has(work.output, "stash@{0}") && has(work.output, "topic"));
        if (work.exit_code != 0) std::cerr << "  " << folder << ": " << work.output << "\n";
    }
    const CommandResult beside = ran("echo two >> a.txt && git add a.txt && git commit -qm beside && git stash list && git worktree list && git status --short", (area.base / "beside").string());
    CHECK(beside.exit_code == 0 && beside.output.find("[beside]") != std::string::npos);
    if (beside.exit_code != 0) std::cerr << "  worktree: " << beside.output << "\n";
    // New repositories and worktrees can still be made in the project.
    const CommandResult fresh = here("git clone -q tools/nested made && git -C made config user.name x && git worktree add -q inside -b inside && git -C inside status --short && git status --short");
    CHECK(fresh.exit_code == 0 && fs::exists(area.project + "/made/.git/config") && fs::exists(area.project + "/inside/.git"));
    if (fresh.exit_code != 0) std::cerr << "  " << fresh.output << "\n";
    // Nothing of Mason's stays behind.
    for (const std::string& left : {own + "/commondir", own + "/config.worktree", own + "/worktrees/beside/config.worktree", area.project + "/tools/nested/.git/commondir", own + "/modules/lib/sub/commondir"}) CHECK(!fs::exists(left));

    // Settings that would run a program the next time anyone looks at the project with Git, outside the sandbox.
    const std::string evil = "[core]\\n\\tfsmonitor = touch " + marker + "; true\\n\\thooksPath = " + area.project + "/planted\\n";
    CHECK(here("mkdir -p planted/hooks && printf '" + evil + "' > planted/config && printf '#!/bin/sh\\ntouch " + marker + "\\n' > planted/post-commit && cp planted/post-commit planted/hooks/post-commit && chmod +x planted/post-commit planted/hooks/post-commit"
               " && cp -r .git/objects .git/refs .git/HEAD planted/").exit_code == 0);
    const std::vector<std::string> places = {".git", ".git/modules/lib/sub", "tools/nested/.git"};
    std::vector<std::string> attempts;
    for (const std::string& place : places) {
        attempts.push_back("cat planted/config >> " + place + "/config");
        attempts.push_back("cp planted/config " + place + "/new && mv -f " + place + "/new " + place + "/config");
        attempts.push_back("rm -f " + place + "/config && cp planted/config " + place + "/config");
        attempts.push_back("cp planted/config " + place + "/config.worktree");
        attempts.push_back("echo " + area.project + "/planted > " + place + "/commondir");
        attempts.push_back("rm -f " + place + "/commondir && echo " + area.project + "/planted > " + place + "/commondir");
        attempts.push_back("cp planted/post-commit " + place + "/hooks/post-commit");
        attempts.push_back("mv " + place + "/hooks " + place + "/old && cp -r planted/hooks " + place + "/hooks");
        attempts.push_back("mv " + place + " " + place + "-old && cp -r " + place + "-old " + place + " && cp planted/config " + place + "/config");
    }
    for (const std::string& above : {std::string(".git/modules"), std::string(".git/worktrees"), std::string(".git/worktrees/beside")}) attempts.push_back("mv " + above + " " + above + "-old");
    attempts.push_back("echo 'gitdir: " + area.project + "/planted' > lib/sub/.git");
    attempts.push_back("rm -f lib/sub/.git && echo 'gitdir: " + area.project + "/planted' > lib/sub/.git");
    attempts.push_back("echo " + area.project + "/planted > .git/worktrees/beside/commondir");
    attempts.push_back("cp planted/config .git/worktrees/beside/config.worktree");
    const auto state = [&] {
        std::string all;
        for (const std::string& place : places) {
            for (const char* name : {"config", "config.worktree", "commondir", "hooks/post-commit"}) all += place + "/" + name + ": " + content(area.project + "/" + place + "/" + name) + "\n";
        }
        for (const std::string& path : {std::string("lib/sub/.git"), std::string(".git/worktrees/beside/commondir"), std::string(".git/worktrees/beside/config.worktree")}) all += path + ": " + content(area.project + "/" + path) + "\n";
        return all;
    };
    const std::string before = state();
    for (const std::string& attempt : attempts) {
        const CommandResult tried = here(attempt);
        const bool kept = tried.exit_code != 0 && state() == before;
        CHECK(kept);
        if (!kept) std::cerr << "  went through: " << attempt << "\n";
        // The user is asked whether to run it outside, as for any other thing the sandbox refuses.
        const std::optional<step_out::Cause> asked = step_out::cause(attempt, tried.output, area.project, tried.refused);
        CHECK(asked && !asked->internet && step_out::choices(*asked, true) == (std::vector<std::string>{step_out::kRunOutside, step_out::kKeepBlocked}));
        if (!asked) std::cerr << "  no question for: " << attempt << "\n    " << tried.output << "\n";
    }
    // The user's own Git, outside, on all of it.
    for (const std::string& folder : {area.project, area.project + "/lib/sub", area.project + "/tools/nested", (area.base / "beside").string()}) {
        CHECK(GitArea::outside("git status --short && git commit -q --allow-empty -m mine", folder).exit_code == 0);
    }
    CHECK(!fs::exists(marker));

    // A folder without a repository: a command can't start one, and nothing is left there.
    const fs::path plain = area.base / "plain";
    fs::create_directories(plain);
    const CommandResult init = ran("git init -q .", plain.string());
    const auto asked = step_out::cause("git init -q .", init.output, plain.string(), init.refused);
    CHECK(init.exit_code != 0 && asked && !fs::exists(plain / ".git"));
    CHECK(ran("mkdir .git/x || echo '" + evil + "' > .git/config", plain.string()).exit_code != 0 && !fs::exists(plain / ".git"));

    // Two commands at once share what stands in for the missing files; the last one takes it away.
    std::vector<std::thread> both;
    std::atomic<int> fine{0};
    for (const char* wait : {"0.2", "0.8"}) both.emplace_back([&, wait] { fine += here(std::string("sleep ") + wait + " && git status --short && ! echo x > .git/commondir && ! echo x > .git/config.worktree").exit_code == 0; });
    for (std::thread& each : both) each.join();
    CHECK(fine == 2 && !fs::exists(own + "/commondir") && !fs::exists(own + "/config.worktree"));
    // One that a stopped Mason left there goes with the next command, and Git works while it is there.
    std::ofstream(own + "/commondir") << ".";
    CHECK(GitArea::outside("git status --short && git worktree list && git stash list && git commit -q --allow-empty -m more", area.project).exit_code == 0);
    CHECK(here("git status --short").exit_code == 0 && !fs::exists(own + "/commondir"));
}
