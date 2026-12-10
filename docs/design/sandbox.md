# Sandbox: what every platform does

Auto runs each command in the platform's own sandbox: a Windows AppContainer under a restricted token, macOS sandbox-exec, Linux bubblewrap with seccomp. The rules below are the same on all three, in the app and in `mason`. Nothing here names a particular tool, package manager or language: the sandbox works from OS categories and from what it actually blocked.

## 1. Where commands may write

- The project.
- The OS temp folder and the user cache root: `%LOCALAPPDATA%\Temp` and `%LOCALAPPDATA%` caches on Windows, `~/Library/Caches` and the per-user temp folder on macOS, `$XDG_CACHE_HOME` (default `~/.cache`) and `/tmp` on Linux.
- On Windows, a persistent sandbox home per project, kept outside the project, so caches survive between commands.
- The project's own writable roots: folders the user allowed, kept in the project settings next to its allowed sites.

Anything else is read-only, and deletes, renames and links inside the writable roots work like they do outside the sandbox.

## 1a. The user's own programs

Commands run the programs installed on the computer, from the user's PATH. Examples are git, dotnet, python with its user-site packages, node, cargo and go. The sandbox restricts what they can write and reach, never which program may start. There is no list of admitted programs and no private copies of runtimes. Anything a toolchain needs from the operating system to build works inside the sandbox: pipes, child processes, file locks and its own caches. This includes MSBuild's node pipes and Python's user site-packages.

## 2. Learning from what was blocked

The sandbox reports the exact path or host it refused, not a guess from the output:

- macOS: deny rules carry a per-run message tag; the run reads the sandbox violation log for that tag.
- Linux: the home folder is an overlay; writes outside the roots land in a throwaway layer that is listed after the command. Other refusals come from EROFS or EACCES paths.
- Windows: the runtime broker records access-denied results with their paths.

When a command failed on such a refusal, Mason asks, with only the choices that apply:

- **Allow writing to `<folder>` for this project** (the nearest sensible folder, never the home folder or a drive root)
- **Allow `<host>` for this project**
- **Run outside the sandbox** (this command only)
- **Keep blocked**

An allowed folder or host is remembered for the project, listed in Settings with the others, and can be removed there. After a yes the command runs again.

Mason asks only about a refusal the failure can be tied to. The command must have failed, and its output must name the path or say that access was denied. A command that ends with an exit code it chose, after a program probed a system file on the way, is not blocked. Windows' own folders (such as `system32\catroot`) and Mason's own writable roots (the sandbox home and temp, the allowed folders) are never offered. A network failure, including a proxy that times out (`ETIMEDOUT`, `ECONNREFUSED`, proxy errors), offers the internet.

A file or folder a command creates inside its writable areas takes that folder's grants. Some programs pass their own owner-only access list, as Python 3.13 and later do for `os.mkdir(mode=0o700)`, pytest's `tmp_path` included. On Windows the broker drops that list before the call. The new folder then inherits the project's grants, as it would without one, and the command can write inside it. Outside the writable areas nothing changes.

## 3. What commands may not change, even inside the project

Writes to these are denied, and creating them is denied too: `.git/hooks`, `.git/config`, `.mason`, `.claude`, `.agents`, `.vscode`, `.idea`, `.envrc`. They run code or give instructions outside the sandbox later. Mason itself still writes its own files there; only sandboxed commands are refused. A command that needs them (such as `git init`) gets the usual question and can run outside the sandbox. Git commits, branches and fetches into `.git` otherwise work.

## 4. What commands may not read

Credential folders and files in the home folder (SSH, cloud, GPG, Docker, Kubernetes, `gh`, netrc, git credentials, package-registry tokens, browser profiles) and Mason's own data folder. The project may add its own paths. Settings has **Block reading outside the project**, which hides the whole home folder except the writable roots.

## 5. Environment

Commands get the user's environment minus secrets: any variable with a name part (split on `_`, any case) of KEY, APIKEY, SECRET, TOKEN, PASSWORD, PASSWD, PASS, CREDENTIAL, CREDENTIALS, AUTH or SESSION, so `GITHUB_TOKEN` and `AWS_SECRET_ACCESS_KEY` go but `GIT_AUTHOR_NAME` and `KEYBOARD` stay, and agent sockets (`SSH_AUTH_SOCK`, `GPG_AGENT_INFO`, `DBUS_SESSION_BUS_ADDRESS`). A project can pass a named variable through, remembered like the other choices.

## 6. Escapes closed

- macOS: only the system services a build needs are reachable; no launching apps, no Apple Events, no launchctl; hard links to files outside the writable roots are refused.
- Linux: `--clearenv` with the filtered environment, `--cap-drop ALL`, `/run/user/<uid>` and other host sockets hidden, and a seccomp filter that blocks connecting to Unix sockets other than Mason's relay, `ptrace`, `unshare`, `mount`, `setns`, `keyctl` and `TIOCSTI`.
- Windows: one stable AppContainer identity per project, granted once and checked again only where files changed; links in the project are allowed and access is checked where they lead; a crash never leaves grants behind beyond that identity.
  - The AppContainer is a plain one, not a less-privileged (LPAC) one, so programs can create sockets. Its token carries no network capability, so what leaves still goes only through Mason's relay (§7).
  - The token is write-restricted: a write also needs a grant to the project's write SID, so writes land only where Mason granted it. Files only the user may read, such as SSH keys, have no entry for app containers and stay unreadable.
  - Deletes and renames outside the writable roots are refused by the runtime broker. A write-restricted token does not cover them: the parent folder's delete-child right is not a write right.
  - Windows PowerShell 5.1 runs under a fully restricted token instead, which its .NET Framework runtime needs to start: every access also needs a grant to the write SID, Mason's reader SID or one of Everyone, Users and RESTRICTED (Windows' own folders grant Users read). The kernel then refuses its deletes outside the writable roots too. A restricting SID matches write grants as well, so Authenticated Users and Interactive are left out: a second drive grants Authenticated Users Modify by default. The fully restricted token is not used for every command for the same reason: it is only as tight as those groups' write grants. The broker sees its file opens like any other program's, so it refuses those deletes too. Its `Remove-Item` reads the drive root first: the one-time setup lets the sandbox read the attributes of every fixed drive's root (this folder only), as it does for the folders above the user profile.
  - The folders above the project and above the user's programs let commands walk through them and list the names in them, that folder only, never the files' contents. Windows resolves a short-style folder name such as `Users`, `Windows` or `AppData` by listing its parent, so `where`, and any program that asks for a path's long name, fails below a folder it cannot list. Mason grants this on the folders the user owns; the one-time setup grants it on `C:\`, `C:\Users` and the other drives' roots.
  - MSYS programs (Git Bash, git's hooks and aliases) make their shared object directory inside the sandbox's own object namespace: Mason's runtime layer redirects it there under either token.

## 7. Network

Off by default. When on, every program reaches the internet through Mason's relay (proxy variables for all commands; on Windows a firewall filter for the sandbox identity allows only the relay), so it is not limited to particular runtimes. On Windows the connect filters match an app container holding Mason's network capability. Their user condition passes all three halves of the access check:

- Everyone, for the normal half.
- The capability, for the app container half.
- The capability's group SID, for the restricted half. The engine checks this right as write-class, so a write-restricted token needs a restricting SID granted. Each sandbox token holds the group SID as one, and nothing grants that SID any file rights.

A package-ID condition keeps Everyone from matching ordinary processes. Windows' app container loopback filter also stops an ordinary process from accepting a loopback connection from an app container. For write-restricted sandbox tokens, that receiving-side block is the actual loopback boundary. So receiving-side filters open only Mason's proxy ports, never other loopback ports; the proxy refuses a connection without the per-run credentials (setup revision 2). `run_command` also runs command scripts on `PATH` (`npm`, `yarn`, a `.bat`) through `cmd /d /s /c`, with each argument quoted; an argument cmd would expand is refused. Approvals are per host and port, HTTP and HTTPS. Resolved addresses must be public. **Local servers** (a project setting) lets a command bind localhost and other commands and the browser reach it.

## 8. Limits

Every command has a timeout (default 120 s, the model may ask for longer up to 10 min) and a process-count limit; the whole process tree is killed at the end, including processes that started their own session or process group (Windows job object, Linux PID namespace, macOS tracked by descendant PIDs).

## 9. Speed

Starting a sandboxed command costs well under 100 ms on every platform once the project's sandbox is set up. No per-command walk of the whole project.

On Windows, Git Bash runs from a per-project copy of Git: MSYS keeps writable state in a shared section of `msys-2.0.dll`, and Windows keeps one image per file, so programs cannot be shared through hard links. The copies, and the runtimes copied before the one-time setup, are kept small and tidy:
- They are stored compressed the way Windows compresses its own files (about half the size; programs load as before).
- Each Mason process holds a lease on the copies it uses. Windows refuses to rename a folder with an open file, so another Mason build (the app beside the CLI) can neither take a copy over nor remove it while it is in use. A copy nobody holds is taken over by a newer build instead of copying Git again.
- Once per process, copies nobody holds are removed when unused for 14 days, or when replaced by a newer copy and unused for a day.

## 10. Tests

Every rule holds whatever shell or program runs the command. The file operations (create, edit, delete, rename, copy, make and remove folders, list) are tested through every shell the platform offers to `run_shell`: on Windows cmd, Windows PowerShell, PowerShell 7 and Git Bash when installed; on macOS and Linux sh, bash and zsh (and fish when installed); plus a direct program (Python or Node) on all three. The same escape list runs on every platform: write outside, delete and rename inside, symlink and hard link out, protected paths, secret reads, environment secrets, Unix sockets and D-Bus (Linux), launching apps (macOS), network off and per-host, local servers, and a denial turning into the right question.
