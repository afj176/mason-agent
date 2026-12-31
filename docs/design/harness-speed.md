# Harness speed and tools: work like Codex and Claude

How the coding agent talks to a local model, what its tools take and return, and how the model server is started,
in the app and in `mason`, on Windows, macOS and Linux. Same behaviour and words everywhere.

Audit on 2026-12-09 (v2.20.0) of a real run (WinUI 3 app, Qwen4 35B-A3B, llama.cpp, RTX 5090):
16 minutes of work, 64-step limit hit, never built. The llama.cpp log showed 501 s reading prompts against 179 s
writing answers; 424 s of that was re-reading a prompt the server had already cached. About 23 of the 64 steps went
to tool friction (stale hashes, re-reads after edits, `create_directory`, a file path given to search, two output-cap
hits). The macOS and Linux harnesses already follow most of the Codex/Claude pattern; Windows is the outlier on tools,
and all three share the server, context, limit, sandbox and model-info gaps.

Nothing here may key on a model name or template family. What a model can do comes from what it declares
(`/props` `chat_template_caps`, GGUF header) and from Mason's record of real runs.

## 1. A stable prompt prefix (prompt cache)

llama.cpp reuses its KV cache only for the unchanged prefix of the prompt. Anything that changes early forces the
whole conversation to be read again.

- The system message and the `tools` array are built **once per request** and never change during it.
  - Windows today rebuilds them every step: workspace file listing, repository map, "Enabled tools for this
    action", outstanding command checks and repair notes (`CodeEngine.cs` `WorkspacePrompt`,
    `refreshInventory`). Freeze them at request start.
  - The file listing and repository map are taken once at request start. Files the run creates or deletes are
    reported in the tool results, not by refreshing the listing.
  - A tool that is not allowed for one step stays in the definitions. Calling it gets a plain refusal result
    ("read_file is paused for this step because the last two reads returned the same text"), instead of the tool
    vanishing from the list.
  - Step-specific guidance (repeated-read pause, outstanding failed checks, repair notes, build reminder) is added as
    a short note at the **end** of the messages, after the last tool result, never in the system message.
- Tool groups (`enable_tools`, macOS and Linux): loading a group adds its tools to the `tools` array, which breaks the
  cache once. Allowed, but only on an actual group load. The system-prompt list of waiting groups is not rewritten
  mid-request.
- Thinking on/off (`chat_template_kwargs.enable_thinking`) is decided once per request, not flipped per step.
- Earlier messages are never edited during a request. The only rewrite is compaction.
- Windows `ResponseSchema` and grammar options are not part of the prompt and may still vary.

Proof: in a 20-step scripted run against llama.cpp, every step after the first keeps at least 90% of the cached
prompt (`f_keep` in the server log), except the step right after a compaction or a group load.

## 2. Native tool calls everywhere, several per response

- Every platform sends OpenAI `tools` and reads streamed `tool_calls` whenever the server declares tool support
  (`/props` → `chat_template_caps.supports_tool_calls`). Windows drops the `macro flint_text` template sniff
  (`AiChat.cs` `FlintTools`); the JSON-envelope + response-schema path remains only for servers that do not declare
  tool support.
- A response may contain several tool calls. They run in order. The run stops the batch at the first call that is
  refused, fails to parse, needs an answer from the user or is declined in review. The rest of the batch gets a
  result saying it was not run. All three platforms keep their existing recovery of `<tool_call>` text and
  near-JSON arguments.
- The prompt says: "You may call several independent tools in one response (for example reading three files); they
  run in order." It replaces "Call exactly one tool at a time" on all three platforms.
- A model response is one step, however many calls it has.
- The per-response output cap is the room left in the context (Windows' native path today caps at 32,768). The
  8,192-token cap remains only for the JSON-envelope fallback.

## 3. Tools that forgive and inform (Claude/Codex parity)

Same names, fields and result wording on all three platforms. Windows keeps its old names working for saved
sessions and internal host actions, but offers only these to the model.

| Tool | Arguments | Notes |
|---|---|---|
| `read_file` | `path`, optional `offset`, `limit` (lines) | Returns numbered lines. Windows keeps `read_lines` as an alias. |
| `write_file` | `path`, `content` | Creates the file, or overwrites it when the model has seen its current text in this request (read or wrote it). Parent folders are created. Windows: replaces `create_file` and `replace_file` for the model; both stay accepted. |
| `edit_file` | `path`, `old_text`, `new_text`, optional `replace_all` | No hash. |
| `apply_edits` | `path`, `edits[]` | No hash. All edits validate before any write. |
| `search_files` | `query`, optional `path` (file or folder), optional `glob` | Windows: `search_text` stays as an alias and accepts a file path. |
| `list_files` | optional `path`, optional `glob`, `limit` | |

- **No hashes from the model.** `expected_sha256` is optional and ignored if present (Windows). The harness keeps,
  per request, the text of each file as the model last saw it (from read, write or edit results). An edit or
  overwrite is refused only when the file changed on disk since then (the user or another program changed it). The
  refusal includes the current numbered text of the region (or the whole file when it is short), so no extra read
  is needed. A file the model never read may be edited when `old_text` matches.
- **Forgiving matches.** `old_text` is tried exactly first. When there is no exact match, it is tried again with CRLF/LF
  normalised, then with trailing whitespace per line ignored, then with leading indentation ignored. A unique match
  is applied, and the result says "matched ignoring whitespace". When nothing matches, the result shows the closest
  lines (numbered, up to 20) so the model can fix its `old_text`. When several places match, it says how many and
  where (line numbers), and suggests more context or `replace_all`.
- **Results show what changed.** Write and edit results return the path, `+a −r` line counts and the changed region
  with 3 lines of context, numbered. Keep language-server notes. The model should never need to re-read to see its
  edit.
- **No `create_directory` offered** (Windows). `write_file` makes folders. The tool stays accepted for old sessions.
- Search caps results at 100 matches with the existing `search_next` cursor. A file `path` searches just that file.

## 4. Model server start

- Batch sizes (Windows and Linux `-b 256 -ub 128` today; macOS sets none):
  - GPU: `-b 2048 -ub 1024`
  - CPU: `-b 2048 -ub 512`
  - Measured on the audit machine, 16K prompt: 1,585 tok/s → 2,463 tok/s.
  - The memory estimate accounts for the larger compute buffer. Fit text that quotes 256/128 is updated.
- Add `--cache-reuse 256` on all three, so a prompt that differs only in a moved chunk reuses it.
- Guessing ahead (`--spec-type`) and experts in system memory (`--n-cpu-moe`): [faster-replies.md](faster-replies.md).
- Default context is the largest ladder step that fits, up to the model's declared maximum, capped at **131,072**
  (today 32,768 on all three). The user's explicit choice always wins. The Library, picker and CLI show the same
  suggestion.

## 5. Compaction that costs one call

- The trigger stays at 75% of the loaded context.
- Windows adopts the macOS/Linux digest: keep the system message and the last 6 messages (fewer when they take more than a
  third of the context), and summarise the middle in **one** tool-less call from a clipped transcript:
  - each message clipped to 1,400 head + 500 tail characters
  - file bodies in tool results replaced by "[read <path>, N lines]"
  - call arguments clipped to 600
  - 48,000 characters in total
- The deterministic ledger stays: user requests verbatim, last command receipts, changed files. In a very small context the
  longest of the older requests give up their middle, and the oldest are left out.
- Batching remains only as the fallback when the clipped transcript still does not fit.

## 6. Sandbox: the harness asks, Codex-style

- When a sandboxed command fails, the harness checks the output for signs that the sandbox caused it:
  - name resolution or connection failures, such as NuGet "Unable to load the service index", npm `ENOTFOUND` /
    `EAI_AGAIN`, pip "Failed to establish a new connection", "Could not resolve host", "Temporary failure in name
    resolution", "No such host is known", "Network is unreachable"
  - access-denied writes outside the workspace
  - the sandbox refusing to start the program
  If it finds one, the **harness** asks the user right away:

  > **This needs the internet** (or: **This was blocked by the sandbox**)
  > `dotnet restore` couldn't reach api.nuget.org from the sandbox.
  > [Run outside the sandbox] [Allow internet for this project] [Keep blocked]

  - Run outside the sandbox: runs it once with the user's account and returns that result.
  - Allow internet: sets this project's internet to Ask and runs it again through the relay.
  - Keep blocked: returns the original failure, plus "The user kept this blocked."
  - The CLI asks the same question with the same three choices.
- The model-driven `outside_sandbox` stays.
- The prompt adds: "Never stop to ask the user in prose because the sandbox blocked something; retry with
  outside_sandbox or let Mason ask."
- Command results: a nonzero exit is a normal result, not a broken step. The model sees `exit N` first. The UI labels a
  nonzero exit "Exit N" instead of "Didn't work"; "Didn't work" is kept for commands that could not run (refused,
  timed out, crashed).
- **Build before finishing.** When the run changed source files and no command ran after the last change, the first
  final answer gets one note back: "You changed files but did not build or run anything since. Build or run the
  tests now, or say why that is not possible here." It is sent once per request.

## 7. Model info: bits per weight

- Read `general.file_type` from the GGUF header (all three platforms) and compute bits per weight as
  file bytes × 8 / `general.parameter_count` (all shards).
- Show it beside the quant label in the Library, picker, in-use row and CLI `/models`: "IQ1_S · 1.6 bits/weight".
- A small model with too few bits gets one line, "Squeezed too far to follow instructions. Try a 4-bit size."
  ([repeating-replies.md](repeating-replies.md) §2). It took the place of a line that went by the bits alone.

## 8. Step limit and continue

- The default step limit goes from 64 to **200**, settable from 1 to 500 (Windows `ActionLimit` today 1–128; macOS
  and Linux fixed at 64). Helpers keep 16.
- At the limit, the pause card has a **Continue** button that resumes the same request with a fresh step budget. In
  the CLI, `/continue` does the same.
- The 30-minute time limit (macOS, Linux) stays.

## 9. Speed across the app

The bottleneck hunts found the same costs on all three platforms. Windows numbers are measured with a fake instant
model; macOS and Linux are from reading the code.

- **Language checks after edits:** each write starts a cold checker process. On Windows this costs 0.4–1.3 s per
  write. Keep one checker per workspace across requests and send it only the changed file. Run it while the next model
  call starts, and attach its findings to the next tool result.
- **When "no errors" is believed:** a server that has just started can say "no errors" before it has read the project
  (sourcekit-lsp does, while a package takes more than about a second to load). Mason lets a server sign up later to be
  asked (`dynamicRegistration`), which sourcekit-lsp and Pyright need before they ask to be asked again, and it follows
  the work a server announces. The first empty answer waits for that request while the server says it is working, within
  the check's time limit. If it announces nothing within 3 seconds, it is asked once more and believed. A server that
  only publishes, such as clangd, is taken at its word.
- **Repository map and project snapshot:** these are rebuilt per write or per request (0.5–0.7 s per refresh on a
  250-file project, 1–6 s at request start). Build them once per request, and keep the index per workspace across
  runs, keyed by modification time and size.
- **Session saves:** use compact JSON, and write in the background so that only the newest copy is written. Use a
  small session index for the sidebar and the CLI, and load a full session only when it is opened.
- **Model start:** check readiness every 75–100 ms, not 500–750 ms. Use a fast check for whether a port is listening
  (a closed localhost port on Windows costs 2 s per connect). An already-running server gets `/health` only, with no
  test reply. Cache runtime `--version` and device lists, and read the GPU off the start path.
- **CLI start:** show the prompt first and find the model in the background.
- **Request labels:** every model request carries its purpose (`X-Mason-Purpose: step|digest|plan|measure|review|test`)
  so that the server log shows who sent it.
- **UI timers and the transcript:** no full-session parsing on timers or on window focus (check the modification time
  first, and parse off the UI thread). Show only the tail of open thinking. Cache rendered blocks for finished turns.

## 10. Windows crash

The Models page read `TextBox.Text` from a worker thread in `BuildModelLibrary` (`crash.txt`,
`RPC_E_WRONG_THREAD`). Read UI values on the UI thread before starting background work. Check the other `Task.Run`
lambdas in `MainWindow*.cs` for the same mistake.

## CLI

Every item above applies to `mason` on each platform: same tools, same prompts, same server flags, same context
default, same sandbox question, `/continue`, and bits per weight in `/models`.
