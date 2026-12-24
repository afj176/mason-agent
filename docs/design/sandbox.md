# Sandbox: what every platform does

Auto runs each command in the platform's own sandbox: macOS sandbox-exec, Linux bubblewrap with seccomp. The rules below are the same on both, in the app and in `mason`. Nothing here names a particular tool, package manager or language: the sandbox works from OS categories and from what it actually blocked.

Windows has no command sandbox since 2026-12-10 (`windows-sandbox-simplify.md`). There, commands run with the user's account and internet, and every command asks first unless a saved rule allows it. Auto still edits files without asking.

## 1. Where commands may write

- The project.
- The OS temp folder and the user cache root: `~/Library/Caches` and the per-user temp folder on macOS, `$XDG_CACHE_HOME` (default `~/.cache`) and `/tmp` on Linux.
- The project's own writable roots: folders the user allowed, kept in the project settings next to its allowed sites.

Anything else is read-only, and deletes, renames and links inside the writable roots work like they do outside the sandbox.

A background run works in a copy of the project. What you chose for the project holds there too: a folder you allowed can be written (its own copy of it, when the folder lies in the project), and a path hidden in the project is hidden in the copy as well. Such a run can commit in its copy, but it can't delete branches or tags, or run `git gc` or `git config`.

## 1a. The user's own programs

Commands run the programs installed on the computer, from the user's PATH. Examples are git, dotnet, python with its user-site packages, node, cargo and go. The sandbox restricts what they can write and reach, never which program may start. There is no list of admitted programs and no private copies of runtimes. Anything a toolchain needs from the operating system to build works inside the sandbox: pipes, child processes, file locks and its own caches.

## 2. Learning from what was blocked

The sandbox reports the exact path or host it refused, not a guess from the output:

- macOS: deny rules carry a per-run message tag; the run reads the sandbox violation log for that tag.
- Linux: the home folder is an overlay; writes outside the roots land in a throwaway layer that is listed after the command. Other refusals come from EROFS or EACCES paths.

When a command failed on such a refusal, Mason asks, with only the choices that apply:

- **Allow writing to `<folder>` for this project** (the nearest sensible folder, never the home folder or a drive root)
- **Allow `<host>` for this project**
- **Run outside the sandbox** (this command only)
- **Keep blocked**

An allowed folder or host is remembered for the project, listed in Settings with the others, and can be removed there. After a yes the command runs again.

Mason asks only about a refusal the failure can be tied to. The command must have failed, and its output must name the path or say that access was denied. A command that ends with an exit code it chose, after a program probed a system file on the way, is not blocked. Mason's own writable roots (the sandbox temp, the allowed folders) are never offered. A network failure, including a proxy that times out (`ETIMEDOUT`, `ECONNREFUSED`, proxy errors), offers the internet.

## 3. What commands may not change, even inside the project

Writes to these are denied, and creating them is denied too: `.git/hooks`, `.git/config`, `.git/config.worktree`, `.git/commondir`, `.git` itself when it is a file, `.mason`, `.claude`, `.agents`, `.vscode`, `.idea`, `.envrc`. They run code or give instructions outside the sandbox later. Mason itself still writes its own files there; only sandboxed commands are refused. A command that needs them (such as `git init`) gets the usual question and can run outside the sandbox. On macOS the names are protected in any mix of capitals, because most Mac disks take them for the same. Git commits, branches and fetches into `.git` otherwise work.

On Linux something empty stands in for each of these that doesn't exist while a command runs. Git in the sandbox passes over it, so `git add -A` commits none of it. A missing `.envrc` is the exception: a command can create one there, and direnv runs none that you haven't allowed. A list in Mason's data folder, `stand-ins`, says which of them are Mason's, and every command holds a lock on those it uses. The last command removes them, whichever Mason it belongs to, and also what a killed Mason left. An empty folder of your own stays.

Nothing can be mounted over a link on Linux. Where `.git/config` or `.git/hooks` is one, all of `.git` is read-only for commands, and so is what the link leads to: a commit then asks to run outside the sandbox. Where `.git` itself is a link and a command removes it, Mason puts it back when the command ends; what the command made there gets another name, and the command's output says so.

One way stays open: a command can make a new repository inside the project, put a file monitor in its settings and add it with `git add`. The next `git status` you run yourself in the project then starts that program.

## 4. What commands may not read

Credential folders and files in the home folder (SSH, cloud, GPG, Docker, Kubernetes, `gh`, netrc, git credentials, package-registry tokens, browser profiles) and Mason's own data folder. The project may add its own paths; one that starts with neither `~` nor `/` counts from the project. Settings has **Block reading outside the project**, which hides the whole home folder except the writable roots.

## 5. Environment

Commands get the user's environment minus secrets: any variable with a name part (split on `_`, any case) of KEY, APIKEY, SECRET, TOKEN, PASSWORD, PASSWD, PASS, CREDENTIAL, CREDENTIALS, AUTH or SESSION, so `GITHUB_TOKEN` and `AWS_SECRET_ACCESS_KEY` go but `GIT_AUTHOR_NAME` and `KEYBOARD` stay, and agent sockets (`SSH_AUTH_SOCK`, `GPG_AGENT_INFO`, `DBUS_SESSION_BUS_ADDRESS`). Git settings given as `GIT_CONFIG_COUNT`, `GIT_CONFIG_KEY_n` and `GIT_CONFIG_VALUE_n` go together, since Git fails without the keys. A project can pass a named variable through, remembered like the other choices.

## 6. Escapes closed

- macOS: only the system services a build needs are reachable; no launching apps, no Apple Events, no launchctl; hard links to files outside the writable roots are refused.
- Linux: `--clearenv` with the filtered environment, `--cap-drop ALL`, `/run/user/<uid>` and other host sockets hidden, and a seccomp filter that blocks connecting to Unix sockets other than Mason's relay, `ptrace`, `unshare`, `mount`, `setns`, `keyctl` and `TIOCSTI`.

## 7. Network

Off by default. When on, every program reaches the internet through Mason's relay (proxy variables for all commands), so it is not limited to particular runtimes. Approvals are per host and port, HTTP and HTTPS. Resolved addresses must be public. **Local servers** (a project setting) lets a command bind localhost and other commands and the browser reach it.

## 8. Limits

Every command has a timeout (default 120 s, the model may ask for longer up to 10 min) and a process-count limit; the whole process tree is killed at the end, including processes that started their own session or process group (Linux PID namespace, macOS tracked by descendant PIDs). On Windows the same timeout holds and a job object kills the tree.

## 9. Speed

Starting a sandboxed command costs well under 100 ms once the project's sandbox is set up. No per-command walk of the whole project.

## 10. Tests

Every rule holds whatever shell or program runs the command. The file operations (create, edit, delete, rename, copy, make and remove folders, list) are tested through every shell the platform offers to `run_shell`: sh, bash and zsh (and fish when installed), plus a direct program (Python or Node). The same escape list runs on every platform: write outside, delete and rename inside, symlink and hard link out, protected paths, secret reads, environment secrets, Unix sockets and D-Bus (Linux), launching apps (macOS), network off and per-host, local servers, and a denial turning into the right question.
