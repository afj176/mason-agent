# What Mason Agent does

Everything here works in the Windows, macOS and Linux apps. Where a feature is reached differently on Windows, the entry says so. Commands in `code` also work in `mason`.

## Working on a project

- **One window.** The sidebar lists each project with its sessions, newest first, and your chats under **Chats**; a dot marks a session with something to review. The session opens in one centred conversation. Its steps fold into one line, such as `Worked 1m 12s · created 6 files · ran 1 command`, that opens to show each one.
- **Sessions by project.** Add a folder and Mason keeps its sessions, files and changes together.
- **What Mason may do.** One access chip in the request box sets it per session: **Plan** (reads and answers; changes nothing, runs nothing), **Ask before changes** (you OK each edit and each command), **Edit files** (edits land; commands ask first) or **Auto** (edits and runs commands in a sandbox limited to the project). New sessions start at Ask before changes, and Shift+Tab in the message box moves to the next level. `/access plan|ask|edits|auto` does the same.
- **Review and commit.** The chip's menu also sets Internet access and two switches: **Review changes when done** (edits land, then you keep or undo each file; off keeps them, and every run can still be undone from its card) and **Also commit after each run**. Settings holds the defaults for new sessions. `/changes review|keep` and `/changes commit on|off` do the same. **More access settings…** shows the shell Mason uses.
- **Auto runs in a sandbox.** Commands can only write inside the project, can't read credential folders such as `~/.ssh`, and and ask before reaching each new site (`/network web` keeps commands offline). When the sandbox blocks a step the request needs, such as a package restore or a compiler it doesn't admit, Mason spots it and asks you right away: **Run outside the sandbox**, **Allow internet for this project** (when the network was the cause) or **Keep blocked**. The agent can also ask to run one command outside the sandbox, saying why; it runs only if you allow it.
- **Long requests.** A request can take up to 200 steps (up to 500 in Settings, or `/steps N`). At the limit Mason pauses, keeps everything, and **Continue** (`/continue`) carries on where it stopped.
- **Approvals you can save.** **Always Allow…** remembers a command, folder or tool for the project. Saved rules are listed in Settings, where you can revoke them.
- **Undo a whole run.** **Undo run** on the result card, or `/undo`, puts back everything the last request changed, including files its commands created or deleted, and `/redo` reapplies it. Files you edited since are left alone.
- **Queue and steer.** While Mason works, queue a follow-up for after it finishes, or steer it to stop and do something else next.
- **Long sessions.** Older messages are summarized when the context fills, and the originals are kept. `/compact` does it now.
- **Fork, export and import.** Start a new session from before an earlier request, or save a session to a file and open it in another project.
- **Your project's files.** **Files** in the session header (Ctrl+Shift+E, ⌘⇧E on macOS) opens the folder tree beside the conversation; files Mason changed carry **A** or **M**. Ctrl+P (⌘P) jumps to its filter. Click a file, or a path in a reply, to read it. Type `@` in the message box to pick a file and send it with the request. In `mason`, `/files` prints the tree, `/files TEXT` finds files, `/files show PATH` prints one with line numbers, and `@path` in a request attaches it.
- **Search.** Ctrl+K (⌘K on macOS) finds sessions, projects, files, commands and chats.

## Checking the work

- **One honest result card.** A run that changed files ends with a card: the files it changed, the checks Mason actually ran (by a test, in a browser) and Review, Keep or Undo. The headline comes from the checks, never from the model saying it is done: **Ready to review**, **Kept N files**, or **N checks failed** with what was expected and what was seen and **Fix it**. A run that changed nothing ends with its reply alone.
- **Questions you answer with a click.** When Mason needs a decision it asks in plain words and the message box offers two to four short answers: click one, press its number, or type your own. At Plan, when a request needs changes, Mason asks for access the same way, and your choice sets the access chip and carries on.
- **The review panel.** **Changes** opens beside the conversation with **Changes**, **Preview** and **Files**. Keep or undo each file, or undo one part of a file; **Keep all** and **Undo all** do every file. Nothing is final until you commit. Click a line number to comment on a line, then **Ask Mason to fix**; unsent comments go with your next message.
- **Language servers.** After each edit, the language server for that file reports errors back to the model, so it fixes them before going on. `/languages` shows which languages are covered and installs a missing server.
- **Your tests.** Name your test command in `mason.workflows.json` and Mason runs it before and after a request that changes files, then tells you whether it passes now, broke, or was already failing. A failure goes back to the model to fix.
- **Pages in a real browser.** Mason can open a project page in a browser, click and type in it, and check it at phone and desktop widths. Write scenarios in `mason.acceptance.json` and ask Mason to verify them.
- **A second opinion.** `/review changes` has the model read the session's changes and comment on them.

## Models

The **Models** page has five tabs: **In use · Picks for this PC · Library · Discover · Engines**.

<picture><source media="(prefers-color-scheme: dark)" srcset="images/models-dark.png"><img src="images/models-light.png" alt="The Models page on In use, before a model is loaded: the best model on this PC with a Load button, the jobs each model does, and this PC's memory, processor and llama.cpp"></picture>

- **In use.** The loaded model, how much graphics memory it takes, and what it can do: what the model file and server declare, and what Mason's record of your own runs has proven. Below it, which model does each job (writes code, looks at pages, searches code, drafts ahead) and this PC's graphics card, memory, processor and llama.cpp.
- **Picks for this PC.** Three picks (quick, balanced and most careful), read live from Hugging Face from publishers whose conversions are widely used, kept only if they declare tool calls, and sized to your memory with a 16k context. **Download and use** gets one and loads it.
- **Mason's coding test.** The same small project every time, run on your PC with the normal agent loop: whether the model finished, how its tool calls went, which checks pass, and how fast. Your results count for more than any list. `/models test` runs it.
- **Context that fits.** Mason starts a model with the largest context your memory holds, up to 128K or the model's own maximum, and the model reuses work it already did on the conversation, so each step starts in a fraction of a second.
- **Library and Discover.** Every model on your computer with its job, whether it fits, its precision (such as `Q4_K_M · 4.8 bits/weight`, with a warning under 3 bits) and how your runs went; search and download from Hugging Face. `/models library` and `/models search` do the same.
- **Engines.** llama.cpp, Transformers and the quantized runtime, and the model servers already running on this computer (`/models connections`). Any OpenAI-compatible server on this computer works, and Transformers weights run through your own Python with PyTorch.
- **Ready means ready.** A model shows Ready only once it has really answered. A message you send while it loads waits and sends when it's ready.
- **A newer llama.cpp.** Mason tells you when one is out for the llama.cpp it manages, and keeps the old build until the new one has answered. A model that needs a newer llama.cpp can't be picked by mistake: it offers **Update and load**.
- **Quick setup.** `/models setup` checks your memory, installs llama.cpp and downloads a coding model that fits, after you confirm.
- **More than one model.** Use a second model for reviews and one that can see pictures, and set temperature and similar options per model.

## Your setup

- **Agents and commands.** Markdown files in `.mason/agents` and `.mason/commands`. Mason also reads the ones in `.claude/` and `.opencode/`.
- **Skills.** Instructions in `.mason/skills/NAME/SKILL.md` that the agent reads when the work calls for them. Mason also reads `.claude/skills` and `.agents/skills`, and skills from installed bundles. Settings lists every skill with where it comes from, switches one off for the project, and makes a new one from a template. `/skill NAME request` runs a request that follows a skill.
- **Tools.** Settings lists every tool the agent can use, by group, with a switch for each. `/tools` does the same in `mason`.
- **The web.** The agent can read a page (`web_fetch`) and search DuckDuckGo (`web_search`). It asks before each new site, reads public HTTPS sites only, and never sends cookies or passwords. **Always** keeps a site for the project. `/network off` turns the web off.
- **MCP servers.** Add a server on this computer and switch on the tools Mason may use. Every call asks first unless you saved a rule.
- **Notes.** Short facts about the project, kept in the Notes tray (Ctrl+Shift+N on Windows and Linux, ⌥⌘N on macOS, or `/note TEXT`). Mason reads every current note, up to 12, with each request. A note can be about a file; when that file changes it is not sent until you keep it again. After a request Mason may suggest one note for you to Remember or Dismiss.
- **Themes.** Five theme families, each in light and dark, shared by the app and `mason`. Choose one in Settings or with `/theme`.

<picture><source media="(prefers-color-scheme: dark)" srcset="images/themes-dark.png"><img src="images/themes-light.png" alt="The same coding session in each theme family, light above dark: Blueprint, Evergreen, Graphite, Kiln and Retro Neon"></picture>

## Updates

- **A new Mason.** Mason checks GitHub once a day and offers a new version at the foot of the sidebar. **Update** downloads it, checks it against the published files, and installs it; Mason restarts and reopens your session, or waits until the run ends. **Install updates automatically** in Settings does it without asking. The Windows portable ZIP opens the release page instead. `/update` and `/update install` in `mason`.

## Beyond one request

- **Chat.** Talk a problem through with a model, apart from your sessions, with documents and pictures attached. Chat can search and read the web, use skills and call your MCP servers, asking first; **Tools** in the request box switches each on or off. It never reads your project or runs commands. `mason chat` continues the same chats in the terminal.
- **Schedules.** Run a request hourly, daily, on weekdays or weekly. Nothing is approved for a scheduled run unless you allow Auto.
- **Notifications.** Your system tells you when a session finishes or needs your approval.
- **Background tasks.** Run a request in its own process that keeps going after you close the app, with its approvals waiting for you.
- **Experiments.** Copy the project into a Git worktree, try something there, and bring back only the changes you want.
- **Pull requests.** Build a draft pull request from the changes you choose and publish it through the GitHub CLI when you say so.
- **A window you attach.** Let Mason read and press the controls of another app's window. It asks before every action.
- **Code search by meaning.** With an embeddings server, the agent can find code from a description.
