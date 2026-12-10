# The mason command line

`mason` is the same agent as the app, in your terminal. The macOS installer and the Linux packages put it on your PATH; on Windows, tick **Add the mason command to PATH** in the installer.

```sh
cd my-project
mason
```

No options are needed. `mason` uses a model that is already running, restarts the one you used last, or lets you pick one of your models, and offers to download one that fits if you have none.

Type a request and each step prints as it finishes. Approvals take one key: `y` once, `a` always for this project, `n` decline. Esc stops a run.

## Commands

| | |
| --- | --- |
| `/files [TEXT]` · `/files show PATH\|N [LINE]` | The project's files as a tree, the ones matching TEXT, or one file with line numbers; `@path` in a request attaches a file |
| `/diff` · `/undo` · `/redo` | See what changed; put back or reapply everything the last request did |
| `/access` | What Mason may do in this session: the level, internet and shell |
| `/access plan\|ask\|edits\|auto` | Set the level: Plan, Ask before changes, Edit files or Auto. `auto` runs commands in your system's sandbox |
| `/changes review\|keep` | Review changes when a run is done, or keep them |
| `/changes commit on\|off` | Also commit after each run |
| `/new` · `/resume` · `/compact` · `/status` | Start, continue, shrink or inspect a session |
| `/continue` · `/steps [N]` | Resume a request paused at its step limit with a fresh budget; show or set the limit (default 200, up to 500) |
| `/sessions delete N` · `/fork N` · `/export` · `/import FILE` | Delete a session (asks first), start over from before request N, or move a session between computers |
| `/reasoning off\|low\|medium\|high` | How long the model thinks before answering |
| `/model` | Switch between running models |
| `/models` | The model in use: its state, memory, what it can do, and which model does each job |
| `/models picks` | Three models sized to this computer, and how yours do on Mason's coding test |
| `/models library [JOB]` · `/models list` | Every model on this computer with its job, fit, your runs and size; a numbered list to start one from |
| `/models test [NAME]` | Run Mason's coding test on the model in use, or on NAME |
| `/models connections` | Model servers running on this computer |
| `/models start` · `/models stop` | Run one of your models, with a context size that fits your memory. It is Ready only after it has answered |
| `/models search TEXT` · `/models download REPO` | Find and download a model from Hugging Face |
| `/models setup` | Install llama.cpp and download a model that fits |
| `/models runtime` | Install or update llama.cpp. `mason` says at start when a newer one is out |
| `/update` · `/update install` · `/update on\|off` | Check for a newer Mason, install it, or switch the daily check |
| `/rules` · `/agent` · `/commands` | Saved approvals, and your agents and commands; `/agent new NAME` and `/commands new NAME` make one |
| `/skills` · `/skills new NAME` · `/skills on\|off NAME` | Every skill and where it comes from; make one; switch one for this project |
| `/skill NAME request` | Run a request that follows a skill |
| `/tools` · `/tools on\|off NAME` | Every tool by group; switch one for this project |
| `/network ask\|web\|off\|default` | `ask` (the default): commands in Auto and the web ask before each new site; `web`: only the web asks, commands stay offline; `off`: no internet; `default`: this computer's setting |
| `/mcp` · `/bundle` · `/policy` | MCP servers, installed bundles and the project's policy |
| `/languages` | The language servers that check your code; install a missing one |
| `/notes` · `/note TEXT` | The notes Mason reads with every request; add one, `/notes about PATH TEXT`, `/notes remove N`, `/notes clear` |
| `/theme` · `/theme light\|dark\|system` | Choose the theme and appearance the app and `mason` share |
| `/review changes` · `/comment` · `/milestone` · `/accept` | Have the model review what changed, pin a comment, track a plan, check pages in a browser |
| `/schedule` · `/task` · `/experiment` · `/deliver` | Scheduled runs, background tasks, worktree experiments and pull requests |
| `/roles` · `/generation` · `/embeddings` · `/window` | Reviewer and visual models, sampling settings, code search, and attaching another app's window |
| `/help` | Everything else |

## Chat

`mason chat` is a plain conversation, apart from your project, that shares its history with the app's Chat. It can search and read the web, use skills and call MCP servers, asking first. `/attach FILE` adds a document or picture, `/reasoning` sets how long the model thinks, `/tools` switches web, skills and MCP, and `/resume` picks up an earlier chat. `mason chat --resume` continues the latest.

## Options

`mason --workspace PATH` opens another folder, `--resume` continues the last session, and `--plan`, `--review`, `--edits` or `--auto` starts at Plan, Ask before changes, Edit files or Auto. To use a server Mason didn't start, pass `--endpoint URL --model ID` for any OpenAI-compatible server on localhost.

Approval rules, models, agents and commands are shared with the app. Sessions started in the terminal are kept separately from the app's.

## In scripts

`mason exec` runs one request and prints its progress as JSON Lines. It runs at Plan unless you pass `--auto`, which runs it at Auto.

```sh
mason exec --workspace . --endpoint http://127.0.0.1:8080 --model MODEL_ID --auto --prompt-file request.txt
```

`mason --help` lists the other operations.
