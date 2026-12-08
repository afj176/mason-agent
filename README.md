<div align="center">

<img src="docs/images/welcome.png" width="200" alt="The Mason Agent bear in work overalls opening a workshop door and waving you in">

# Mason Agent

**Make the next move clear.** A coding agent that runs on your own local models, as a native app for Windows, macOS and Linux and as `mason` in your terminal.

[Website](https://masonagent.site) · [All releases](https://github.com/afj176/mason-agent/releases)

**Download:** [Windows installer](https://github.com/afj176/mason-agent/releases/latest/download/MasonAgent-Setup-x64.exe) · [macOS installer](https://github.com/afj176/mason-agent/releases/download/preview/MasonAgent-macos.pkg) · [Linux .deb](https://github.com/afj176/mason-agent/releases/download/preview/mason-agent-linux-amd64.deb) · [more options](#install)

</div>

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/code-dark.png"><img src="docs/images/code-light.png" alt="A Mason Agent session on Windows: projects, sessions and chats in the sidebar, the conversation in the centre, and the result card: Ready to review, the three changed files, the tests Mason ran, and Review changes, Keep all and Undo all"></picture>

Add a project folder, ask for a change, and review every edit before you keep it. Your code and your conversations stay on your computer: models are reached only on localhost, and there is no account and no telemetry.

## Quick start

1. [Install](#install) the app for your system.
2. Open **Models**. **Picks for this PC** suggests three coding models sized to your computer; choose **Download and use**. If Mason has no llama.cpp yet, set it up under **Engines**.
3. Add a project folder and describe a change.

Or in a terminal, with no options:

```sh
cd my-project
mason
```

A GPU is recommended. Mason shows whether each model fits in your memory before you start it.

## What it does

- **One window.** Projects, their sessions and your chats in the sidebar; one conversation in the centre.
- **An honest result.** A run that changed files ends with one card: the files, the checks Mason actually ran, and Review, Keep or Undo. A run reads as passed only when a check proved it.
- **Questions you click.** Mason asks in plain words and offers short answers on the message box; at Plan it asks for access the same way.
- **One access level.** A chip under the message box sets what Mason may do in the session: Plan, Ask before changes, Edit files or Auto. Shift+Tab switches it. Changes can wait for your review when a run is done, and Mason can commit after each run. The review panel has Changes, Preview and Files: keep or undo each file or each part, and comment on a line to ask Mason to fix it.
- **Auto, with no review.** Switch review off and pick Auto, and Mason keeps each change as it lands: the card says **Kept N files**, and **Undo run** puts the whole run back.
- **A sandbox for Auto.** In Auto, commands run in your system's sandbox, limited to the project and with no network unless you allow a destination.
- **Undo a whole run.** Undo puts back everything a request changed, including files its commands created or deleted. Files you edited since are left alone.
- **Your own models.** GGUF models run through llama.cpp, with no separate server to start. Transformers weights and any OpenAI-compatible server on localhost work too.
- **Models sized to your computer.** Picks for this PC are read live from Hugging Face and sized to your memory, and Mason's coding test shows how your own models really do. A model shows Ready only once it answers; a message you send while it loads waits and sends when it's ready.
- **Updates in the app.** Mason offers new versions and downloads and installs them for you. It tells you when a newer llama.cpp is out, and a model that needs one offers **Update and load**.
- **Checks before it says done.** Language servers check each edit, and your project's tests run before a request finishes, so the model fixes what they catch.
- **Your agents, commands and MCP servers.** Markdown agents and slash commands in `.mason/`, and the ones you keep in `.claude/` and `.opencode/`. MCP tools are called only when you switch them on.
- **Chat.** Talk a problem through with a model, apart from your coding sessions, with documents and pictures attached. Chats are listed in the sidebar.
- **Notes.** Keep short facts about the project in Notes. Mason reads every one with each request, and can suggest one for you to keep.
- **Schedules and notifications.** Run a request hourly, daily or weekly, unattended. Your system tells you when a session finishes or needs you.
- **Themes.** Five theme families, each in light and dark, shared by the app and `mason`.

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/modes-dark.png"><img src="docs/images/modes-light.png" alt="Two result cards for the same run. Left, Edit files with review when done: Ready to review, with Review changes, Keep all and Undo all. Right, Auto with no review: Kept 3 files, with See changes and Undo run."></picture>

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/themes-dark.png"><img src="docs/images/themes-light.png" alt="The same coding session in each theme family, light above dark: Blueprint, Evergreen, Graphite, Kiln and Retro Neon"></picture>

There is much more: experiments in worktrees, pull request drafts, background tasks, pages checked in a real browser. See [everything Mason Agent does](docs/features.md).

## Install

### Windows

Download from the [latest release](https://github.com/afj176/mason-agent/releases/latest):

- **Installer** (`MasonAgent-Setup-x64.exe`): installs for your Windows account with no administrator rights, and can add `mason` to your PATH. Requires Windows 11.
- **Portable ZIP** (`MasonAgent-win-x64.zip`): extract the folder anywhere and run `MasonAgent.exe`. Runs on Windows 11 and on Windows 10 version 2004 or later. Add its `bin` folder to your PATH for `mason`.

Both are x64 and need nothing else installed. Releases are not code-signed yet, so Windows SmartScreen may warn on first run: choose **More info → Run anyway**.

Settings and sessions are kept in `%LOCALAPPDATA%\MasonAgent`. To keep them beside a portable copy, put an empty file named `portable.flag` next to `MasonAgent.exe`.

### macOS

For macOS 14 or later on Apple silicon and Intel. Download from the [release page](https://github.com/afj176/mason-agent/releases/tag/preview):

- **Installer** ([`MasonAgent-macos.pkg`](https://github.com/afj176/mason-agent/releases/download/preview/MasonAgent-macos.pkg)): puts Mason Agent in Applications and `mason` in `/usr/local/bin`.
- **App only** ([`MasonAgent-macos.zip`](https://github.com/afj176/mason-agent/releases/download/preview/MasonAgent-macos.zip)): drag the app into Applications, then choose **Agent → Install Command Line Tool…** if you want `mason`.

The app is not notarized by Apple, so macOS blocks it the first time. Open **System Settings → Privacy & Security** and choose **Open Anyway**.

Settings and sessions are kept in `~/Library/Application Support/MasonAgent`.

### Linux

For x64. Download from the [release page](https://github.com/afj176/mason-agent/releases/tag/preview):

- **Debian and Ubuntu** ([`mason-agent-linux-amd64.deb`](https://github.com/afj176/mason-agent/releases/download/preview/mason-agent-linux-amd64.deb)), for Ubuntu 24.04 or newer:

  ```sh
  sudo apt install ./mason-agent-linux-amd64.deb
  ```

- **Other distributions** ([`mason-agent-linux-amd64.tar.gz`](https://github.com/afj176/mason-agent/releases/download/preview/mason-agent-linux-amd64.tar.gz)): installs for your user under `~/.local`. It needs GTK 4, gtkmm 4.10, libadwaita 1.4 and libcurl, and lists any that are missing.

  ```sh
  tar -xzf mason-agent-linux-amd64.tar.gz
  cd mason-agent-*-linux-amd64 && ./install.sh
  ```

Install bubblewrap to use Auto; without it, Auto refuses to run commands instead of running them unprotected. Mason Agent is tested on Ubuntu 24.04 and has not been tried on other distributions yet.

Settings and sessions are kept in `~/.local/share/MasonAgent`.

## The mason command line

`mason` is the same agent in your terminal. Run it in a project folder: it uses a model that is already running, restarts the one you used last, or helps you pick or download one.

Type a request and each step prints as it finishes. Approvals take one key: `y` once, `a` always for this project, `n` decline. Esc stops a run.

| In a session | |
| --- | --- |
| `/diff` · `/undo` · `/redo` | See what changed; put back or reapply everything the last request did |
| `/access` · `/access plan\|ask\|edits\|auto` | What Mason may do: Plan, Ask before changes, Edit files or Auto, plus internet and shell |
| `/changes review\|keep` · `/changes commit on\|off` | Review changes when a run is done, or keep them; commit after each run |
| `/new` · `/resume` | Start a session, or continue an earlier one |
| `/models` | The model in use and its jobs; `picks`, `library`, `test`, `connections` and `list` show the rest, and `start`, `search`, `download` and `setup` manage them |
| `/update` | Check for a newer Mason; `/update install` installs it |
| `/notes` · `/note TEXT` | The notes Mason reads with every request; add one, `/notes remove N`, `/notes clear` |
| `/theme` | Choose the theme the app and `mason` share |
| `/help` | Everything else |

[More on the command line](docs/cli.md), including options and use in scripts.

## More

- [Everything Mason Agent does](docs/features.md)
- [Install details](docs/install.md): getting a model, where your data is kept, requirements

## Build from source

Each platform is its own native project: WinUI 3 and C# in [`windows/`](windows), SwiftUI and Swift in [`macos/`](macos), GTK 4 and C++ in [`linux/`](linux). [Building from source](docs/contributing.md) has the steps for each.

## Privacy

Everything stays on your computer: projects, sessions, chats and settings live in your local profile, and models are reached only on localhost. Mason Agent connects to the internet only for these: a daily check on GitHub for a newer Mason (which you can switch off) and llama.cpp, reading model picks from Hugging Face on the Models page, and what you ask for: searching or downloading models, installing an update, setting up the optional quantized runtime, or allowing a specific destination for a sandboxed command. There is no telemetry.

## License

[MIT](LICENSE). Manrope is used under the SIL Open Font License 1.1; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
