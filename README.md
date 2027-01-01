<div align="center">

<img src="docs/images/welcome.png" width="200" alt="The Mason Agent bear in work overalls opening a workshop door and waving you in">

# Mason Agent

**A coding agent that runs on your own models.** A native app for Windows, macOS and Linux, and `mason` in your terminal.

[Website](https://masonagent.site) · [All releases](https://github.com/afj176/mason-agent/releases)

**Download:** [Windows installer](https://github.com/afj176/mason-agent/releases/latest/download/MasonAgent-Setup-x64.exe) · [macOS installer](https://github.com/afj176/mason-agent/releases/latest/download/MasonAgent-macos.pkg) · [Linux .deb](https://github.com/afj176/mason-agent/releases/latest/download/mason-agent-linux-amd64.deb) · [other downloads](#install)

</div>

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/code-dark.png"><img src="docs/images/code-light.png" alt="A Mason Agent session on Windows: projects, sessions and chats in the sidebar, the conversation in the centre, and the result card: Ready to review, the three changed files, and Review changes, Keep all and Undo all"></picture>

Add a project folder, ask for a change, and review every edit before you keep it. Your code and conversations stay on your computer: the models run locally, and there is no account and no telemetry.

## Quick start

1. [Install](#install) the app for your system.
2. Open **Models**. Choose one from the list, or type in it to search Hugging Face for one that fits your computer, then press **Load**. If llama.cpp isn't installed yet, set it up under **Engine**.
3. Add a project folder and describe a change.

Or in a terminal:

```sh
cd my-project
mason
```

A GPU is recommended. Mason shows whether each model fits in your memory before you start it.

## What it does

- **One window.** Your projects, sessions and chats are in the sidebar, and the conversation is in the centre.
- **You trust a folder first.** A project's own instructions, workflows and hooks can steer the model and run programs, so Mason asks once, the first time you open a folder.
- **You set the access.** A chip under the message box sets what Mason may do in the session: Plan (read and answer only), Ask before changes, Edit files, Auto or Full access. Shift+Tab switches it.
- **Review what changed.** A run that changes files ends with a card listing them. Open the diff, then keep or undo each file or each part of one. Comment on a line to ask Mason to fix it.
- **Auto.** Switch review off and pick Auto, and Mason keeps each change as it makes it. On macOS and Linux, commands run in the system's sandbox: they can change only the project, and have no network unless you allow a destination. On Windows, commands run as you, so Mason asks the first time it wants to run one. Choose **Always allow** and commands that start the same way run without asking in that project, or **Allow all commands this session** to stop the asking until you close Mason. Settings lists these rules, and you can add your own there, also ones that always refuse, such as `git push`.
- **Full access.** When you trust the run, Full access stops all asking for that session: edits, commands and sites go ahead, outside any sandbox. Your "Always deny" rules still apply, the chip turns amber so it is never on by surprise, and new sessions start back at Ask before changes.
- **Undo a whole run.** Undo puts back everything a request changed, including files its commands created or deleted. Files you have edited since are left alone, and so is a file when Mason can't tell whether the run made it; both are named. A file you saved while the run worked goes back to your version.
- **Answer with a click.** When Mason needs a decision it asks in plain words and offers short answers to pick from.
- **Errors caught early.** Language servers check each edit and report errors to the model, so it fixes them before going on.
- **Your own models.** Mason runs GGUF models through llama.cpp and starts it for you. Transformers weights work too, and so does any OpenAI-compatible server on this computer or, once you add it, in your own network.
- **Models that fit your computer.** Mason shows how much context each model can hold in your graphics memory before you load it, and how fast each one answers here once it has run.
- **Uses your apps.** Turn on computer use in Settings and Mason can see the screen and click, type and scroll in apps on your computer. It asks before using each app: **Allow for this session**, **Always allow** or **Deny**. Browsers are view only and terminals click only, other apps are hidden while it works, and Esc stops it.
- **Design.** Ask Mason to design a page, a screen or a design system and it draws them as HTML and SVG frames in `design/`, so Git, review and Undo cover them like any other file. The Design tab beside Changes, Preview and Files shows the frames redrawing as Mason writes them. Pages, phone screens, slides and posters are grouped and lined up, and one click asks Mason for the sizes that are missing. **Look** changes the colours, spacing and titles of every frame at once, **2 to match** shows where pages of a set disagree, and an open page stretches to any width. Click an element to comment on it, change text in place, try values with knobs, or ask for variants side by side. Export a frame as PNG, PDF, SVG or a standalone HTML page, or choose **Build it** to have Mason build it into your app. Pages shown here and in Preview can't reach the web, so keep their fonts and scripts in the project. Drawings in Mason's replies show inline.
- **Chat.** Talk a problem through with a model, separately from your coding sessions. You can attach documents and pictures.
- **Themes.** Nine theme families in light and dark, shared by the app and `mason`. Try `mason theme tidepool`, `saffron`, `rosewood` or `ultraviolet`.

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/modes-dark.png"><img src="docs/images/modes-light.png" alt="Two result cards for the same run. Left, Edit files with review when done: Ready to review, with Review changes, Keep all and Undo all. Right, Auto with no review: Kept 3 files, with See changes and Undo run."></picture>



<picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/computer-dark.png"><img src="docs/images/computer-light.png" alt="A session that used Paint: Used Paint · 5 steps opened to Took a screenshot, Clicked Rectangle, Dragged on the canvas, Pressed Ctrl+S and Typed toolbar-icon.png, with the next ask below: Let Mason use Paint? Allow for this session, Always allow, Deny"></picture>

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/design-dark.png"><img src="docs/images/design-light.png" alt="A design session: the Drew 2 frames card and a logo drawn inline in the conversation, and the Design tab with home.html open, two numbered comment pins on it, and the chip 2 comments · home.html above the message box"></picture>

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/themes-dark.png"><img src="docs/images/themes-light.png" alt="The same coding session in all nine theme families, light beside dark: Blueprint, Evergreen, Graphite, Kiln, Retro Neon, Tidepool, Saffron, Rosewood and Ultraviolet"></picture>



### Also

- **Your files.** A file tree beside the conversation, `@` in the message box to attach a file, and Ctrl+K (⌘K) to search sessions, projects and files.
- **Long work.** Queue a follow-up while Mason works, or steer it to do something else. There is no step limit unless you set one in Settings or with `/steps`; if Mason sees the model repeating itself it tells the model, then asks you whether to keep going. `mason exec --max-steps N` limits one scripted run. Older messages are summarized when the context fills.
- **Background agents.** Run a request in its own copy of the project, then review and apply what it did.
- **Pull requests.** Build a draft pull request from the changes you choose and publish it with the GitHub CLI.
- **A browser and the web.** The model can open a project page in a browser, click, type and scroll through it, take screenshots and read the console, read a web page and search the web. It asks before each new site. Searches go to DuckDuckGo unless you choose SearXNG, Brave Search or Tavily in Settings.
- **Agents, commands, skills and MCP servers.** Write them as Markdown files in `.mason/`. Mason also reads the ones you keep in `.claude/` and `.opencode/`, and offers to take over the servers in a project's `.mcp.json`. MCP tools are used only when you switch them on.
- **Notes.** Keep short facts about a project in Notes. Mason reads them with every request, and can suggest new ones.
- **One model, or several.** Chat and code use the model in the title bar. Load another alongside it when both fit, and switch instantly.
- **Schedules and notifications.** Run a request every hour, day or week. You get a system notification when a session finishes or needs you.
- **Updates.** Mason checks GitHub once a day, tells you when a new version is out and installs it for you. A Windows copy from the ZIP shows you what to copy instead. Mason does the same for llama.cpp. On the Models page it also shows when a model you downloaded has a newer version, and downloads only the files that changed. You can switch the checks off in Settings.

## Install

All downloads are on the [latest release](https://github.com/afj176/mason-agent/releases/latest).

### Windows

- **Installer** ([`MasonAgent-Setup-x64.exe`](https://github.com/afj176/mason-agent/releases/latest/download/MasonAgent-Setup-x64.exe)): installs for your Windows account with no administrator rights, and can add `mason` to your PATH. Requires Windows 11.
- **Portable ZIP** ([`MasonAgent-win-x64.zip`](https://github.com/afj176/mason-agent/releases/latest/download/MasonAgent-win-x64.zip)): extract it anywhere and run `MasonAgent.exe`. Runs on Windows 11 and on Windows 10 version 2004 or later. Add its `bin` folder to your PATH for `mason`. To update it, copy the files of the new ZIP over it; your `data` folder stays.

Both are x64 and need nothing else installed. Releases are not code-signed yet, so Windows SmartScreen may warn the first time: choose **More info → Run anyway**.

Git for Windows is optional and lets commands run in Git Bash.

### macOS

For macOS 14 or later, on Apple silicon and Intel.

- **Installer** ([`MasonAgent-macos.pkg`](https://github.com/afj176/mason-agent/releases/latest/download/MasonAgent-macos.pkg)): puts Mason Agent in Applications and `mason` in `/usr/local/bin`.
- **App only** ([`MasonAgent-macos.zip`](https://github.com/afj176/mason-agent/releases/latest/download/MasonAgent-macos.zip)): drag the app into Applications, then choose **Agent → Install Command Line Tool…** if you want `mason`.

**Seeing “Not Opened”?** macOS may block the installer or app because Apple hasn't notarized Mason Agent. Only continue if you trust the download.

1. Click **Done** to keep the file.
2. Open **System Settings → Privacy & Security** and scroll down to **Security**.
3. Click **Open Anyway** next to `MasonAgent-macos.pkg` or **Mason Agent**, then confirm when prompted.
4. For the `.pkg`, finish the installation and open **Mason Agent** from **Applications**.

### Linux

For x64.

- **Debian and Ubuntu** ([`mason-agent-linux-amd64.deb`](https://github.com/afj176/mason-agent/releases/latest/download/mason-agent-linux-amd64.deb)), for Ubuntu 24.04 or newer:

  ```sh
  sudo apt install ./mason-agent-linux-amd64.deb
  ```

- **Other distributions** ([`mason-agent-linux-amd64.tar.gz`](https://github.com/afj176/mason-agent/releases/latest/download/mason-agent-linux-amd64.tar.gz)): installs for your user under `~/.local`. It needs GTK 4, gtkmm 4.10, libadwaita 1.4, WebKitGTK 6.0 and libcurl, and lists any that are missing. `./install.sh --uninstall` removes it.

  ```sh
  tar -xzf mason-agent-linux-amd64.tar.gz
  cd mason-agent-*-linux-amd64 && ./install.sh
  ```

Install bubblewrap to use Auto. Without it, Auto refuses to run commands instead of running them unprotected. Mason Agent is tested on Ubuntu 24.04 and has not been tried on other distributions yet.

### Getting a model

Mason Agent doesn't include a model. Open **Models › Discover** to see what is new on Hugging Face and fits this computer, or say what you need: "reads images under 20 GB". Each model shows how much context it gets here, its coding score and which build to take. Your own engine works out what fits before anything is downloaded, and you can pick another build at any time. When other apps hold memory, Mason also shows what would fit with nothing else open. Downloading leaves the running model in place.

In the terminal, `mason discover` opens the same thing full screen. Use `/models` for the model in use and your files, and `/models picks` for recommendations. Use `--page 2` on `/models library` or `/models picks` to see the next page. [Model setup and CLI examples](docs/design/models-page.md)

**Other ways to connect a model**

- **GGUF files you already have.** Mason finds them and runs them with llama.cpp.
- **A server you already run**, such as llama.cpp, LM Studio or Ollama, on this computer or another one in your network.
- **Transformers weights**, through your own Python with PyTorch and Transformers installed.

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/models-dark.png"><img src="docs/images/models-light.png" alt="Mason Agent showing a model, its build, the best context size for this computer, the other context sizes it can run at, and how graphics memory is used."></picture>

### Where your data is kept

| | |
| --- | --- |
| Windows | `%LOCALAPPDATA%\MasonAgent` |
| macOS | `~/Library/Application Support/MasonAgent` |
| Linux | `~/.local/share/MasonAgent` |

Set `MASON_DATA_HOME` to use another folder. With the Windows portable ZIP, an empty file named `portable.flag` next to `MasonAgent.exe` keeps everything in a `data` folder beside the app.

When Mason can't read one of these files, it names it and leaves it as it is, so nothing you set is lost. If the Windows app ever closes by itself, `crash.txt` in this folder says why.

## The mason command line

`mason` is the same agent in your terminal. Run it in a project folder. It uses a model that is already running, starts the one you used last, or helps you download one.

Type a request and each step is printed as it finishes. To approve a step, press `y` (once), `a` (always, for this project) or `n` (decline). A command also offers `2`, all commands this session. Esc stops a run.

| In a session | |
| --- | --- |
| `/diff` · `/undo` · `/redo` | See what changed; put back or reapply everything the last request did |
| `/access plan\|ask\|edits\|auto\|full` | Set what Mason may do: Plan, Ask before changes, Edit files, Auto or Full access |
| `/rules` | What is always allowed or refused in this project. Add with `/rules deny git push` or `/rules allow edits src/`, remove with `/rules revoke 2` |
| `/changes review\|keep` | Review changes when a run is done, or keep them |
| `/computer` | Computer use: `on` or `off`, and which apps are always allowed or denied (`forget NAME`, `deny NAME`) |
| `/design` | List the frames in `design/`; `open NAME` shows one in Mason Agent, and `system`, `variants NAME` and `export NAME` do the rest |
| `/files` · `@path` | See the project's files; attach one to a request |
| `/new` · `/resume` | Start a session, or continue an earlier one |
| `/models` | The model in use; `builds`, `picks`, `library`, `start`, `search`, `download`, `update` and `setup` do the rest |
| `/discover` | Models that are new and fit, or a search: `/discover reads images under 20 GB`, then `get 1`, or `1 builds` to choose a build |
| `/thinking auto\|off\|low\|medium\|high` | How much the model thinks in this session |
| `/update` | Check for a newer Mason; `/update install` installs it |
| `/theme` | Choose the theme the app and `mason` share |
| `/help` | Every other command |

`mason chat` is a plain conversation that shares its history with the app's Chat. Each start is a new chat; `mason chat --resume` goes on with the last one.

**Options.** `mason --workspace PATH` opens another folder and `--resume` continues the last session that isn't open in another terminal. `--plan`, `--review`, `--edits`, `--auto` or `--full-access` sets the access level. To use a server Mason didn't start, pass `--endpoint URL --model ID`.

**In scripts.** `mason exec` runs one request and prints its progress as JSON Lines. It defaults to Plan, and it uses the tools, MCP servers, skills, notes and rules you set up in Mason. Use `--edits` for file edits or `--auto` for commands subject to the platform and project permissions. Add `--fail-on-approval` to exit with status 2 if any operation required interactive approval, even when the model recovered. The `run.checks` event reports the count in `approvalsUnavailable`. In a folder you haven't trusted yet, the project's own workflows, hooks, MCP servers and imports are left out, and `leftOut` in the same event says so: open it once in `mason`, or add `--trust` to say that you trust it.

```sh
mason exec --workspace . --endpoint http://127.0.0.1:8080 --model MODEL_ID --auto --prompt-file request.txt
```

## Build from source

Each platform is its own native project: WinUI 3 and C# in [`windows/`](windows), SwiftUI and Swift in [`macos/`](macos), GTK 4 and C++ in [`linux/`](linux). [Building from source](docs/contributing.md) has the steps for each.

## Privacy

Everything stays on your computer. Projects, sessions, chats and settings are kept in your user profile, and models are reached only on this computer. If you add a model server in your own network, your messages and the code its model reads go there. Mason Agent connects to the internet only to check GitHub once a day for a newer Mason and a newer llama.cpp (you can switch this off), to read model picks from Hugging Face on the Models page and look there once a day for newer versions of the models you downloaded (the same switch), and to do what you ask for: search or download models, install an update, or reach a destination you allow. When the model searches the web, your search words go to the search provider you chose.

There is no account and no telemetry.

## License

[MIT](LICENSE). The downloads also contain the work of others: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) names each part and its licence.
