// "Restart now" after an update (docs/design/review-fixes.md §25): Mason starts from the place the new program is in,
// once the old one has ended.
#include "updates.hpp"

#include <sys/wait.h>

void test_restart_after_update() {
    Sandbox box;
    const fs::path prefix = box.base / "prefix", program = prefix / "bin" / "mason-agent";
    fs::create_directories(program.parent_path());
    fs::create_directories(prefix / "share" / "mason-agent");
    // Both installers put a new file in the place of the one that runs, and Linux says so at the end of its path.
    const CommandResult replaced = shell::run("cp -L /bin/sleep " + shell::quote(program.string()) + " && (" + shell::quote(program.string()) + " 20 & p=$!; sleep 0.3; install -m755 /bin/sleep " + shell::quote(program.string()) +
                                                  "; readlink /proc/$p/exe; kill $p)", Workspace(box.project), false, 30);
    CHECK(trim(replaced.output) == program.string() + " (deleted)");
    for (const auto& [kind, path] : std::vector<std::pair<updates::Kind, fs::path>>{{updates::Kind::Deb, "/usr/bin/mason-agent"}, {updates::Kind::Tarball, program}}) {
        const fs::path now = updates::program_path(path.string() + " (deleted)");
        CHECK(now == path && updates::install_kind(now) == kind && updates::relaunch_target(kind, now) == path);
    }
    CHECK(updates::program_path(program) == program && updates::program_path("").empty());
    std::ofstream(box.base / "odd (deleted)") << "x";
    CHECK(updates::program_path(box.base / "odd (deleted)") == box.base / "odd (deleted)");

    // The new one waits: until the old one has ended it would only hand over to it and leave.
    const auto makes = [&](const std::string& name) {
        fs::remove(program);
        std::ofstream(program) << "#!/bin/sh\necho started > " << shell::quote((box.base / name).string()) << "\n";
        fs::permissions(program, fs::perms::owner_all);
        return box.base / name;
    };
    const auto old_one = [&](int longest, useconds_t lives) {
        const pid_t child = fork();
        if (child == 0) {
            updates::relaunch_after_exit(program, longest);
            usleep(lives);
            _exit(0);
        }
        return child;
    };
    const auto comes = [](const fs::path& file, int tenths) {
        for (int i = 0; i < tenths && !fs::exists(file); i++) usleep(100'000);
        return fs::exists(file);
    };
    const fs::path after = makes("after");
    pid_t old = old_one(30, 2'500'000);
    CHECK(!comes(after, 20));
    waitpid(old, nullptr, 0);
    CHECK(comes(after, 50));
    // One that never comes to its end does not keep the new one away.
    const fs::path beside = makes("beside");
    old = old_one(1, 6'000'000);
    CHECK(comes(beside, 40) && waitpid(old, nullptr, WNOHANG) == 0);
    waitpid(old, nullptr, 0);
    // Without a program to start, Mason is told and stays open.
    CHECK_THROWS(updates::relaunch_after_exit(prefix / "bin" / "gone"));
}

void test_update_archive() {
    // The archive of a release holds install.sh beside its folders. It is found wherever the file system lists it.
    Sandbox box;
    const std::string name = "mason-agent-99.0.0-linux-amd64";
    const fs::path prefix = box.base / "prefix", program = prefix / "bin" / "mason-agent";
    std::string parts;
    for (const char* folder : {"a", "bin", "c", "d", "e", "f"}) box.write("made/" + name + "/" + folder + "/file", "x"), parts += " " + name + "/" + folder;
    box.write("made/" + name + "/install.sh", "#!/bin/sh\nset -e\nmkdir -p \"$PREFIX/bin\"\necho new > \"$PREFIX/bin/mason-agent\"\n");
    parts += " " + name + "/install.sh";
    for (const char* folder : {"share", "u", "v", "w", "x", "z"}) box.write("made/" + name + "/" + folder + "/file", "x"), parts += " " + name + "/" + folder;
    const Workspace workspace(box.project);
    CHECK(shell::run("tar -czf whole.tar.gz -C made" + parts + " && tar -czf none.tar.gz -C made " + name + "/bin", workspace, false, 30).exit_code == 0);
    CHECK(updates::install(box.project / "whole.tar.gz", updates::Kind::Tarball, program) == "Installed." && read_file(program) == "new\n");
    CHECK_THROWS(updates::install(box.project / "none.tar.gz", updates::Kind::Tarball, program));
}
