# Access in the request box (board A, "Composer access")

Approved 2026-12-08. Board: [Mason Agent — reimagined › Composer access › A](https://claude.ai/artifact/3argEqcpbKcoWPu4ytKCHS#artboard-AccessPicker).
Replaces Build/Ask, the "When Mason changes files" chip and the Access item in the `+` menu. Same on Windows, macOS
and Linux; the CLI uses the same words. Claude Code and Codex both show one access level beside the prompt; Mason does too.

## The chip

One chip in the request box's control row, after the project chip and `+`: pencil icon, the level's name, chevron.
Tinted with the theme accent (light accent fill, accent-dark text, 1 px accent border), 28 px high like the other
controls. At the right of the row, before the context count and Send: `Shift+Tab to switch` (11 px muted), hidden
when the box is narrow or when `Esc Esc to rewind` shows. Shift+Tab in the message box moves to the next level.

## The menu

Opens above or below the chip, 400 px wide:

- Group label `WHAT MASON MAY DO`.
- Four rows, a ✓ on the current one, name (13 px semibold) over a muted line:
  - **Plan** — Reads and answers. Changes nothing, runs nothing.
  - **Ask before changes** — You OK each edit and each command.
  - **Edit files** — Edits land; asks before running commands.
  - **Auto** — Edits and runs commands in a sandbox limited to this project.
- Divider, then three lines:
  - **Internet** with today's choices (Off / Web asks / All ask, the same words on every platform) at the right.
  - **Review changes when done** switch (on = the result card offers Review; off = kept automatically, still undoable).
  - **Also commit after each run** switch.
- The shell and other advanced access settings stay where they are today, reached from a quiet `More access settings…`
  link under the switches.

## How levels map onto what sessions store (no stored format changes)

| Level | ask-only / Mode | Permission |
|---|---|---|
| Plan | ask (ask-only on) | unchanged |
| Ask before changes | build | ReviewEdits |
| Edit files | build | WorkspaceEdits |
| Auto | build | Auto |

A session in build with the ReadOnly (Look only) permission shows as **Plan**; choosing any other level sets build and
that permission. The switch "Review changes when done" is the changes mode review (on) or keep (off). New sessions
start at **Ask before changes** with the switch from Settings (default on).

## CLI

`/access` names the level first: `Ask before changes · Internet asks`. `/access plan|ask|edits|auto` sets it (`look`
stays accepted and means plan). `/changes review|keep` sets the switch, `/changes commit on|off` the commit switch.

## What the model is told

The model hears the same four names the user sees, and nothing else: never "Build mode", "Ask mode", "read-only
mode", "permission mode" or "write permission". Every request's system prompt carries this line in place of the old
mode and permission lines:

> Access level: {Name}. {Detail} The user sets it with the access chip under the message box (Plan, Ask before
> changes, Edit files, Auto; Shift+Tab switches), or /access in the terminal. You cannot change it. If the request
> needs more access than this level allows, say which level it needs and ask the user to pick it from the access chip.

The general instructions say "at Plan" / "at the Auto level" / "when the level allows changes" where they used to say
Ask mode, read-only mode, Build mode or Auto mode, and "never change the access level yourself".

Tool refusals use the level's name and say how to change it:

| When | Refusal |
|---|---|
| A file write, edit or new folder at Plan | Plan doesn't change files. If the request needs changes, ask the user to pick Ask before changes, Edit files or Auto from the access chip under the message box. |
| A command at Plan | Plan doesn't run commands. If the request needs them, ask the user to pick Ask before changes, Edit files or Auto from the access chip under the message box. |
| A language server at Plan | Plan doesn't start language servers. Use navigate_code for text matches. |
| A browser preview at Plan | Plan doesn't open browser previews. Use the Website button to open a local page manually. |
| A tool only Auto allows | This tool needs the Auto access level. If it is needed, ask the user to pick Auto from the access chip. |
| Helpers or an attached window below a level that changes files | … needs an access level that can change files: Ask before changes, Edit files or Auto. |

User-facing words follow the same rule: background runs, schedules and the welcome page say Plan / Auto, not
read-only, and new sessions start at Ask before changes.
