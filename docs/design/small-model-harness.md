# Small-model harness fixes

Status: building. One pull request, all three platforms, from the Pformer run of 2026-12-10 (Qwen4 35B-A3B, 32K window).

## What went wrong in that run

- `dotnet` crashed inside the Windows Auto sandbox, so 11 of 15 commands asked to run outside it.
- One command printed a 75 KB file into a 32K window. Command output is passed whole up to 64 KB; every file write repeated its first 60 lines; web pages came 20,000 characters at a time. The run compacted 4 times in 11 minutes and then re-read its own files.
- 4 of 7 web searches said "No results". DuckDuckGo was answering with its bot check (HTTP 202), not with results.
- "Always allow" for `cd PerfMonitor && dotnet build` offered the rule `cd PerfMonitor`. Rules match by plain prefix, so `dotnet build` would also have allowed `dotnet build && anything`.
- The ask showed `"C:\Program Files\Git\bin\bash.exe" --noprofile --norc -c "…"` as its title, across the whole window.
- Each compaction counted as "Mason caught 1, 2, 3, 4", and the context reading showed 37k / 32k.

## 1. No command sandbox on Windows

As decided on 2026-12-10, Windows follows Claude Code: commands run with the user's account. This replaces the plan in `windows-sandbox-simplify.md`. macOS and Linux keep their sandboxes.

- Auto edits files without asking. A command asks the first time; "Always allow" saves a project rule (section 3), and a matching command then runs without asking.
- The AppContainer sandbox, the runtime broker, private program copies, the network relay and hook, the firewall rules and `Mason.SandboxSetup` are deleted.
- Commands have the user's own internet. `web_fetch` and `web_search` still ask once per new host.
- `outside_sandbox` and `reason` are not offered to the model on Windows.

## 2. Tool results sized to the model's window

What the model gets back from a tool is capped at about a tenth of the window, between 4,000 and 30,000 characters (32K window: about 13,000). When there is no declared window, Mason uses 32K. The activity and the UI keep the full text.

- Command output, file reads, fetched pages, search results and MCP results keep their start and end, and say how much was left out of the middle and how to get it (a narrower command, `offset`, a line range).
- `write_file` and `create_file` answer with one line: `Created path (+24 −0).` No file text comes back.
- Edits answer with the changed lines and three lines around each change, within the same cap.

## 3. Command rules that understand chained commands

- A command is split into parts at `&&`, `||`, `;`, `|` and line breaks outside quotes. A leading `cd DIR` part is dropped.
- An allow rule matches a part when the part starts with the rule at a word boundary: `dotnet build` matches `dotnet build -c Release`, not `dotnet buildx`.
- A command runs without asking only when every part matches an allow rule and no part matches a deny rule. A part with `$(` or a backtick always asks.
- "Always allow" offers the first remaining part's program and its first argument when that argument is not an option (`dotnet build`, `git status`, `npm test`). It never offers a `cd`.

## 4. The ask

- The title is the command the model wrote: the shell script for `run_shell`, the program name and arguments for `run_command`. The shell's own path and flags are not shown.
- One small line under it: the shell and the folder, relative to the project (`Git Bash · in PerfMonitor`).
- The card is no wider than the message box. The command sits in a monospace box that wraps and scrolls past about eight lines.

## 5. Web search that says when it is refused

When DuckDuckGo answers with its bot check (HTTP 202, or a page with no results and its `anomaly` script), the model is told: `DuckDuckGo refused this automated search. Search is unavailable for now; fetch a documentation address you know with web_fetch.` Mason does not retry or work around the check. "No results" is only said when the page really has no results.

## 6. Compaction

- A compaction is not a "Mason caught" entry. It is one muted line in the thread where it happened: `Context compacted · 26k → 14k`.
- The context reading never goes above the window. It shows the last prompt the model accepted.

## 7. No model, no send

A message sent with no model to answer used to go out anyway, fail with "connection refused", and leave the user's message
sitting in the thread with no reply and no error. Now the composer says so before anything is sent, in Coding and in Chat.

- **When it applies.** No model is chosen, or the chosen model is one Mason runs and it is not running or loading. A server
  the user runs themselves (LM Studio, Ollama, their own llama.cpp) is not gated: Mason cannot tell whether it is up, and a
  failure there shows in the thread as before.
- **Switching models.** On Windows, opening a session or changing the running models refreshes the connection in Coding
  and Chat. If the saved managed model has stopped, Mason uses the sole running replacement that can do the job.
  When several qualify, **Use running model** lets the user choose above the draft. A running selection or an external
  connection stays selected. A reload of the same model uses its new port.
- **What it looks like.** Send is disabled; typing still works and the draft is kept. A line sits above the message box,
  in the same box style as "Your message will send when the model is ready.":
  - stopped model Mason knows: `No model is running.` · primary button `Load <model name>` · button `Open Models`
  - no model chosen: `Choose a model to start.` · button `Open Models`
- **Load** starts that model the way Models does (its remembered context and device) and the line turns into the existing
  "Your message will send when the model is ready." hold. Send is enabled again once it is loading or running.
- **The line updates by itself** when a model starts or stops anywhere in the app (Models page, title-bar chip, CLI).
- **Interactive CLI.** Coding and Chat check the selected model ID before a new request. If an automatically chosen
  local model disappears, the CLI can use a single available local replacement, even when it reuses the same port.
  With several options, use `/model` to list them and `/model NUMBER` to choose. An explicit `--endpoint` or
  `/model` choice stays pinned during the session. A failed request is never replayed on a different model.
