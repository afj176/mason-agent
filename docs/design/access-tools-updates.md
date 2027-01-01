# Access, Tools and update notices

The spec for one change that ships on Windows, macOS, Linux and every CLI in the same pass. The design canvas is
https://claude.ai/artifact/CP8Y32xjmyELf9YjbMxd6h (boards Prototype, Tools, AddTools, ChatTools, Platforms, Cli).

The words below are exact. Every platform uses them as written, in the same order.

## 1. The request box (Code)

The permission dropdown and the Environment button (the shell-named button added in 2.9.0) are replaced by two chips,
placed after the model picker:

- **Access chip.** It shows a shield icon and the label `<mode short> · <internet short>`, for example `Auto · Internet asks`.
  It opens the Access popover.
- **Tools chip.** It shows a toolbox icon, `Tools` and a count pill holding the number of rows in the Tools popover that
  are effectively on. It opens the Tools popover.

On Windows, the footer status line under the request box ("Workspace sandbox · network …") is removed, because the
Access chip now says it.

## 2. Access popover

The title is **What Mason can touch**, with the subtitle `This session · <project name>`.

### Changes

A radio list. This setting is the session permission, stored where it is stored today.

| Name | Detail | Short label | CLI word | Existing value |
|---|---|---|---|---|
| Look only | Reads and answers. No edits, no commands. | Look only | look | read-only (askOnly / readOnly) |
| Ask before each change | Shows every edit and command for your OK. | Ask first | ask | review edits |
| Edit files, ask for commands | Changes files in this project; asks before running anything. | Edits | edits | workspace edits |
| Auto | Edits and runs commands in a sandbox limited to this project. | Auto | auto | auto |

### Internet

A three-way segmented control. This is the session network setting, stored where `/network` stores it today.

| Name | Detail | Short label | CLI word | Stored value |
|---|---|---|---|---|
| Off | No internet. Web tools are off and commands stay offline. | Offline | off | session network `off` |
| Web asks | Web search and page reading ask before each new site. Commands stay offline. | Internet asks | web | session network `web` |
| All ask | Web tools and commands both ask before each new site, HTTPS only. | All ask | all | session network `ask` |

New sessions start at All ask unless this computer's setting says otherwise (`/network computer`), so a package restore asks instead of failing.

Under the control, show the Detail of the selected mode. The selected segment is the session's **effective** mode: its own
choice, or else the computer's setting.

### Advanced (collapsed by default)

The collapsed row reads `Command shell: <name>`.

- **Windows:** the existing shell combo (Automatic (no shell) / Command Prompt / PowerShell 7 / Git Bash). Rename the
  "Recommended" item to `Automatic (no shell)`. Show the `Set up PowerShell Auto…` button and its one-line note only
  while PowerShell 7 is selected and not yet set up.
- **macOS and Linux:** a read-only line with the shell path, for example `/bin/zsh`, followed by `Auto runs commands in a
  sandbox limited to this project.`, or by `The sandbox is unavailable here, so Auto refuses commands.` when there is no
  sandbox.

Last comes a `Project settings` link, which opens the existing project/harness settings.

## 3. Tools popover

The title is **What Mason can use**, with the subtitle `In this project · <n> on`. There is a `Find a tool` filter field on
the right, which filters rows by name.

The switches are **per project**. They use the existing policy, skill and MCP enable functions, the same ones Settings
uses. Do not add new storage.

The popover has three groups, in this order:

1. **Built in.** One row per existing built-in tool group, as Settings already groups tools. Toggling a row switches every
   tool in that group. A group whose tools are all always-on shows an `Always on` pill instead of a switch. Use these
   display names for groups that contain these tools, and keep the existing group names otherwise:
   - read_file, list_files, search: **Files and search**, detail `Read, list and search this project`
   - run_command, run_shell, run_workflow, start_job, start_terminal: **Run commands**, detail per mode: Look only →
     `Off in Look only` (row locked off), Ask first and Edits → `Asks before each run`, Auto → `Runs in the sandbox`
   - web_fetch, web_search: **Web search and pages**. Internet Off → `Off while Internet is off` (row locked off);
     otherwise `Asks before each new site`
   - browser / preview tools: **Browser preview**, detail `Open and check pages of your app`
   - desktop window tools: **Desktop windows**, detail `Read and, with your OK, operate another app`

   "Locked off" means the switch is shown off and disabled. It is a display state only, and the stored project policy
   does not change.
2. **Skills.** One row per skill, with the switch "Use NAME in this project" and detail `Project skill` or `Your skill`.
3. **Connectors · MCP.** One row per MCP server, with the "Enable NAME" switch and detail
   `<Local program | HTTP on this computer | HTTPS on HOST> · <n> tools` (leave out the tool count when it isn't known).

Rows have accessible names (`Use <name>`). Groups with no rows show one muted line: `None yet`.

At the bottom: an **Add tools…** primary button, which opens the Add tools dialog, and a `Project settings` link.

## 4. Add tools dialog

A modal window titled **Add tools**. A left list of four sections, each with its name and blurb:

- **Skills** · Instructions for recurring work. Body: "A skill is a folder of instructions Mason reads when a request
  matches it. Project skills travel with the repo; yours follow you to every project." Buttons: `New skill…` (the
  existing new-skill flow) and `Show skills folder` (opens the project's skills folder, creating it if needed).
- **Connectors** · Tool servers (MCP) on this computer. Body: "Connectors use MCP. Mason runs them on this computer and
  asks you which of their tools it may call." Then the existing add-server form, reworded: Name, How it runs
  (`Local program` / `HTTP or HTTPS`), `Program and arguments` or `Address`, the button `Find its tools`, and the
  discovered tools as checkboxes tagged `reads` or `changes things` where known, followed by `Add connector`. Use the
  existing discovery and allow-list code.
- **Extensions** · Bundles of skills and connectors. Body: "An extension bundles skills, connectors and commands.
  Installing one adds them all, each still switchable on its own." Button: `Choose extension…` (the existing bundle
  install), then list the installed extensions with their existing actions.
- **Language support** · Precise code navigation. Two lists, using the existing language catalogue and state:
  **In this project** (the languages with files in the project, plus `TypeScript and JavaScript · Built in` when the
  project has scripts) and then **All languages** (every language in the catalogue, about 35, with a `Find a language`
  filter). Each row shows the name and its state: `Installed · <server>`, an `Install` button when Mason can install it,
  or the setup hint in muted text when it can't. A language in the first list is not repeated in the second.

Opens on Skills. Closing it refreshes the Tools popover.

## 5. Chat

The Chat Tools popover keeps today's three per-conversation switches (Web, Skills, MCP) as the checklist:

- **What Mason can use**, subtitle `This chat · <n> on`
- Rows: `Web search and pages`, `Skills`, `Connectors · MCP`
- `Add tools…` (the same dialog)
- The chip reads `Tools <n>`

## 6. Commands: CLI and every app's request box

The same commands work in each CLI (Windows `Mason.Cli`, macOS `mason`, Linux `mason`), and the app's Code request box
on every platform handles them too, answering in the transcript or as a notice (as macOS does for `/network` today).

- `/access` prints:
  ```
  What Mason can touch · this session
    Changes   ○ look   ○ ask   ○ edits   ● auto
    Internet  ○ off    ● web asks   ○ all ask
    Shell     <name or path>
  /access auto · /access internet off
  ```
- `/access look|ask|edits|auto` sets Changes. `/access internet off|web|all` sets Internet.
- `/tools` prints the Tools popover as text: groups in caps, `●`/`○` per row, a short id, the display name and the
  detail, then `/tools on NAME · /tools off NAME · /tools add`. Locked rows print their lock detail.
- `/tools on|off NAME` switches a row, matched by short id or display name, case-insensitive.
- `/tools add` lists `skill`, `connector`, `extension` and `language` with one-line descriptions. `/tools add connector`
  runs the existing `/mcp add` flow. `/tools add skill` runs `/skills new`. `/tools add extension` runs
  `/bundle install`. `/tools add language` runs `/languages install`.
- Old commands keep working unchanged: `/permission`, `/read`, `/review`, `/edits`, `/auto`, `/network`, `/policy`,
  `/skills`, `/mcp`, `/bundle`, `/languages`.
- The CLI status/prompt line, wherever it shows the permission today, shows `<access label> · Tools <n>`.
- `/help` lists `/access` and `/tools` and their subcommands.

## 7. Update notices

The app tells people when a newer Mason release is out. It never downloads or installs anything by itself.

- **Source:** `https://api.github.com/repos/afj176/mason-agent/releases/latest`. Read `tag_name` (strip a leading `v`)
  and `html_url`. Compare it with this build's version (major.minor.patch, numerically). Send no identifying data, and
  use a generic User-Agent: `MasonAgent-UpdateCheck`.
- **When:** at app start and while the app stays open, at most once every 24 hours. Cache the last check time, the latest version and its URL in the
  Mason data folder (`update-check.json`). The check is in the background and never blocks startup, and failures are
  silent.
- **Setting:** Settings › General gets a switch **Check for updates** (on by default) with a note that
  starts `Once a day, Mason asks GitHub for the latest release and, while Models is open, Hugging Face for newer versions of your
  downloaded models.` and says that nothing about you or your projects is sent. When it is off, neither request is made
  ([model-pages.md](model-pages.md), section 7).
- **App notice:** a dismissible notice. Windows uses an InfoBar under the title bar, macOS a banner strip at the top of
  the window, and Linux an AdwBanner. The text is `Mason <x.y.z> is available.` with a `What's new` button (opens
  `html_url`) and a close button. Dismissing hides it for that version only.
- **CLI notice:** at start, use the cached result and refresh the cache in the background. If a newer version is known,
  print one dim line after the banner: `Mason <x.y.z> is available: <html_url>`. Commands:
  `/update` checks now and prints the result, `/update off` switches checks off and `/update on` switches them back on.
  The CLI and the app share the one setting.
- **Tests:** a unit test for the version comparison (2.9.0 < 2.10.0, 2.9.0 = v2.9.0, 2.9.1 > 2.9.0, junk → no notice),
  and one for the 24-hour throttle using the cache file.
