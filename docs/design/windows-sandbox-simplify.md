# A simpler Windows sandbox

Status: proposal, not decided. Nothing here is built.

## The problem

Mason's Windows sandbox works, but it is about 5,400 lines of C# and 400 lines of native code, and most Windows bugs come from it. Some cases need a one-time administrator setup. The aim is to replace it with the simplest design that still keeps the rules in `sandbox.md`.

## What the others do

**Claude Code** has no native Windows sandbox. It sandboxes on macOS, Linux and WSL2, and sends Windows users to WSL2. There is nothing to copy.

**Codex** has three Windows modes.

| | `unelevated` | `elevated` | `mxc` |
|---|---|---|---|
| What it is | The user's own token, write-restricted, with a made-up SID per workspace | Two hidden local accounts; commands run as one of them | Microsoft's execution container, made with one Windows call |
| Administrator step | None | Once: creates the accounts, firewall rules and read entries | None |
| Network blocked | No | Yes | Yes |
| Secrets unreadable | No | Yes | Yes |
| Status in Codex | Fallback | What most users run | Off by default, marked under development |

Codex evaluated AppContainer, which Mason uses, and rejected it.

## What we measured

**The `unelevated` design, run on a Windows 11 PC through cmd, PowerShell 5.1, Python and Node** (probe in `%TEMP%\wr-token-probe-*`):

- Creating, appending and renaming in place outside the workspace are refused by Windows.
- **Deleting is not.** Files and whole folders outside the workspace can be deleted, and moved into the workspace. A deny entry on a protected folder stops writes into it but not deleting its files or renaming it.
- Network is open. Files only the user may read are readable.
- No grants are needed on the folders above a project. git, `where`, `dotnet` and npm work.
- Git Bash did not start while another Git Bash was running outside the sandbox. PowerShell 5.1 runs in its constrained mode. Python's `mkdir(mode=0o700)` makes a folder it then cannot write.

So this mode is simple, but it does not stop the escape Mason closed this month, and it has its own shell problems.

**Microsoft's container, read from its source and issue tracker and probed (not run) on the same PC:**

- Easy to call: an official .NET package (`Microsoft.Mxc.Sdk`), or one Windows function with a policy blob. The PC qualifies (Windows 11 24H2 build 26100.9278 or later).
- The policy fits: writable folders, read-only folders and denied folders, set per command, with nothing left on the user's folders.
- It lists what it refused in a file after the command ends. Refused network connections are not listed.
- Open bugs today: Git Bash cannot fork; `dotnet build` cannot open its pipes; `del` and `Remove-Item` are refused inside writable folders; a command's background children are killed when it ends; a kernel leak fails after about 3,300 sandboxes until a reboot.
- The package sends four telemetry events to Microsoft with no way to turn them off. Calling the Windows function directly avoids that.

## What this means

No design is both simple and strong on Windows today.

- The container is the right end state: no setup, no entries on folders, no broker, enforced by Windows. It is not usable as the default until Microsoft fixes Git Bash, `dotnet build` and `del`.
- Codex's `elevated` mode is strong and has no broker, but it needs the administrator step every time, creates local accounts, and fails on managed PCs. Codex itself now calls it a legacy fallback. Rewriting Mason onto it would be a large change to a design on its way out.
- Codex's `unelevated` mode would be a step down from what Mason ships.
- Mason's AppContainer sandbox is the only one that blocks network and secret reads without an administrator. That is why it is complicated.

## The plan

The goal is to delete today's sandbox, not keep it. The order is set by when the container becomes usable.

1. **Freeze today's sandbox.** Bug fixes only. No new grants, broker hooks or setup steps.
2. **Build the container backend now, behind a setting.** One class that turns a project's rules into a container policy and runs the command. Run the existing suites against it unchanged: delete-escape, hidden-path, shell, user-programs, network-proxy and agent-loop. Their results are the list of what still blocks the switch. Call the Windows function directly, or use the package only if its telemetry can be turned off.
3. **Switch the default per PC when the suites pass there.** The blockers are Microsoft's: Git Bash, `dotnet build`, `del`. Track them; rerun the suites on each Windows update.
4. **Delete the AppContainer sandbox, the broker, the private program copies and the setup program** once the container is the default on supported Windows.
5. **On Windows too old for the container**, Auto asks before each command instead of running sandboxed. No second sandbox to maintain.

Until step 3, Windows users keep today's protection. After step 4, the Windows sandbox is one policy and one call.

## Decisions needed

- Whether older Windows may lose sandboxed Auto at step 5, or needs a weaker mode in the style of Codex's `unelevated`.
- Whether Microsoft's package with its telemetry is acceptable, or Mason calls Windows directly.

## Sources

- Codex: `openai.com/index/building-codex-windows-sandbox`, `learn.chatgpt.com/codex/windows/windows-sandbox.md`, `openai/codex` (`codex-rs/windows-sandbox-rs`, `codex-rs/mxc-sandbox`).
- Microsoft: `microsoft/mxc` (`docs/backends/process-container`, issues 1962, 1706, 1622, 1676, 1599, 1843, 1487).
- Claude Code: `code.claude.com/docs/en/sandboxing`.
