// The Auto sandbox on Linux (docs/design/sandbox.md): bubblewrap for the file system and namespaces, a seccomp filter
// Mason installs itself just before the command starts, a filtered environment, and the project's own sandbox choices.
#pragma once
#include "sandbox_git.hpp"
#include "saved_rules.hpp"
#include "stand_ins.hpp"
#include "util.hpp"

#include <set>

namespace mason::sandbox {

/// What a project chose for its sandbox, kept beside its allowed hosts (the approval rules of the project).
struct ProjectSettings {
    std::vector<std::string> writable;   ///< §1 folders the user allowed commands to write
    std::vector<std::string> deny_read;  ///< §4 the project's own paths commands may not read
    std::vector<std::string> env_pass;   ///< §5 variables passed through although their names look secret
    bool hide_home = false;              ///< §4 Block reading outside the project
    bool local_servers = false;          ///< §7 a server one command starts is reachable by later commands and the browser
    std::string problem = "";            ///< why there are none, when their file can't be read
};

/// The folder of the engine's own store, hidden from commands: Mason's data folder unless it was given another (tests, the
/// app's store, the journal of mason exec). `choices` is where the project choices are kept, when that is not there.
const fs::path& settings_home();
void use_home(const fs::path& home, const fs::path& choices = {});

ProjectSettings load(const fs::path& home, const std::string& workspace);
/// Each adds or removes one entry; adding an existing one changes nothing. A writable folder is created when missing,
/// and is refused when it is the home folder, the root or anything above them.
void allow_write(const fs::path& home, const std::string& workspace, const std::string& folder);
void forget_write(const fs::path& home, const std::string& workspace, const std::string& folder);
void deny_read(const fs::path& home, const std::string& workspace, const std::string& path);
void forget_deny_read(const fs::path& home, const std::string& workspace, const std::string& path);
void pass_env(const fs::path& home, const std::string& workspace, const std::string& name);
void forget_env(const fs::path& home, const std::string& workspace, const std::string& name);
void set_hide_home(const fs::path& home, const std::string& workspace, bool on);
void set_local_servers(const fs::path& home, const std::string& workspace, bool on);
/// A project's saved rules for a copy of it that is a project of its own. What is hidden is hidden at both places, and a
/// writable folder of the project is the copy's own.
std::vector<saved_rules::Rule> rules_in_copy(std::vector<saved_rules::Rule> rules, const std::string& project, const std::string& copy);
/// /sandbox in the command line: lists, adds and removes the project's sandbox choices.
std::string command(const std::string& rest, const fs::path& home, const std::string& workspace);

/// §3 the project paths sandboxed commands may neither change nor create.
const std::vector<std::string>& protected_paths();
/// §4 the credential folders and files in the home folder, relative to it.
const std::vector<std::string>& secret_paths();
/// §5 whether a variable is a secret: a name part (split on "_", any case) of KEY, APIKEY, SECRET, TOKEN, PASSWORD,
/// PASSWD, PASS, CREDENTIAL(S), AUTH or SESSION, an agent socket, or a setting given to Git.
bool secret_name(const std::string& name);
/// The environment a sandboxed command gets: `variables` (NAME=value) without secrets, plus the project's pass-throughs.
std::vector<std::pair<std::string, std::string>> environment(const std::vector<std::string>& variables, const std::vector<std::string>& pass);

/// Everything one sandboxed run needs to know.
struct Policy {
    std::string workspace, home, cache, data_folder;
    std::string copied_from = "";        ///< the project the workspace is a copy of, when it is one
    ProjectSettings project;
    std::string relay_folder;            ///< the network relay's socket folder, visible inside when set
    std::string relay_socket;            ///< the relay socket; the in-sandbox forwarder carries 127.0.0.1:3128 to it
    std::string executable;              ///< this program, started inside as the sandbox's first process
    std::string overlay_upper, overlay_work;  ///< §2 the home folder's throwaway layer, when the kernel and bubblewrap allow it
    bool shared_network = false;         ///< §7 the command joins the project's long-lived network instead of a new one
    long process_limit = 0;
    std::vector<std::pair<std::string, std::string>> env;
    GitFiles git;                        ///< the files that tell Git where to look and what to run
    std::vector<std::string> stand_ins;  ///< §3 the protected folders that only stand in for missing ones in this run, by name
};

/// The policy for a folder now: the home and cache folders, Mason's data folder, and the saved choices of its project,
/// which is `project` for a copy.
Policy policy_for(const std::string& workspace, const std::string& project = "");
/// The bubblewrap arguments for a policy, up to (not including) the program it starts. Pure: tests read it.
std::vector<std::string> arguments(const Policy& policy);
/// The program bubblewrap starts: this program as `sandbox-exec`, which applies the process limit and the seccomp
/// filter (and starts the relay forwarder) before it becomes `shell -c command`.
std::vector<std::string> inner_command(const Policy& policy, const std::string& shell, const std::string& command);

/// §2 whether bubblewrap and the kernel can give the home folder a throwaway layer (checked once).
bool overlay_supported();
/// The paths written into a throwaway layer, as they are in the home folder.
std::vector<std::string> overlay_writes(const fs::path& upper, const std::string& home);
/// Paths a failed command's output says were refused (EROFS, EACCES), outside the project and the writable folders.
std::vector<std::string> refused_paths(const std::string& output, const Policy& policy);
/// The folder to offer for a refused path: the nearest sensible one, never the home folder or the root, and only one
/// the user can write. Empty when there is none.
std::string folder_to_allow(const std::string& path, const std::string& home);

/// §3 what stands in for the protected paths that are missing, made just before a command and removed after it.
std::vector<StandIn> stand_ins_for(const Policy& policy);

/// §6 the seccomp program, as raw BPF instructions (struct sock_filter, 8 bytes each), for the build's architecture.
std::vector<uint64_t> filter_program();
/// The syscalls the filter refuses, by name, for the tests and /sandbox.
std::vector<std::string> blocked_calls();

/// §7 the project's long-lived network: one network namespace per project in this Mason process, where commands bind
/// localhost and reach each other, with its ports forwarded to this computer's localhost for the browser.
/// Returns the door's process id (0 when it cannot be made); `relay_socket` is where its port 3128 leads.
int shared_network(const std::string& workspace, const std::string& relay_socket);
/// The ports listening in a project's shared network that are forwarded to this computer.
std::vector<int> forwarded_ports(const std::string& workspace);

/// The default process limit for one command (§8), settable for tests.
extern long process_limit;

/// When a program is started as `PROGRAM sandbox-exec ...`, this does the sandbox's first steps and becomes the shell;
/// otherwise nothing.
std::optional<int> maybe_exec(int argc, char** argv);

}  // namespace mason::sandbox
