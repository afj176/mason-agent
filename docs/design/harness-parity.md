# Harness parity: what every platform does

The agent's tools and loop match Codex and Claude Code on Windows, macOS and Linux, in the apps and in `mason`. Nothing here depends on a list of tools, models or folder names; behaviour comes from what the project, the server and the model declare.

## 1. Ignore rules

One ignore engine on all platforms: nested `.gitignore`, `.git/info/exclude`, the global git excludes file, and `.masonignore`. It filters listing, search and the repository map. It never blocks reading or editing a path the model names. The only paths refused by name are secrets: `.git` internals, private keys, `.env` files. No hard-coded build-folder lists.

## 2. Model server drops

A dropped connection, an incomplete stream, a 5xx or a 429 retries the same step with backoff (1, 2, 4, 8, 16 s; Retry-After wins), discarding partial output. After the retries the run pauses with **Continue**, never ends as failed.

## 3. Tool calls written as text

When the server returns a call as text, Mason reads it in whatever format the model's chat template uses. The markers come from the template itself (llama.cpp `/props`, Ollama's template, the GGUF `tokenizer.chat_template`), and bodies may be JSON or `<parameter=name>` blocks. Several calls per response are accepted. Almost-JSON arguments are repaired, but only between the values: what stands in quotes stays as the model wrote it, and a text that never ends is never closed (`review-fixes.md`, sections 6 and 11). A response that can't be read goes back to the model with the reason, at least twice, before the step fails.

## 4. Project instructions

Layered, as in Codex and Claude Code: the user file (`~/.mason/AGENTS.md`, also `~/.codex/AGENTS.md` and `~/.claude/CLAUDE.md`), then the repository root, then each folder down to the file being worked on. `AGENTS.md` and `CLAUDE.md` count the same, and `CLAUDE.local.md` is read too. `@path` imports are followed one level, and a project's file can import only files inside the project (`review-fixes.md`, section 4). Too long is clipped with a note, never an error.

## 5. Sizes

Reading and editing work on text files up to 2 MiB on every platform; `read_file` pages larger files with offset and limit. A reply is never refused for its length.

## 6. apply_patch

`apply_patch` takes the Codex patch format (add, update with context hunks, delete, move). It goes through the same staleness check, review and undo as `edit_file`. It is offered with the other file tools. Where a hunk without context goes, and several sections for one file: [review-fixes.md](review-fixes.md), section 24.

## 7. Search

`search_files` takes `pattern` (literal by default, `regex: true` for a regular expression), `case_sensitive`, `context` lines, `output_mode` (`lines`, `files`, `count`), `path` and `glob`. It uses ripgrep when one is installed or bundled, and the built-in scanner otherwise, with the same ignore rules and the same results.

## 8. Commands

`run_shell` takes `command`, `directory` and `timeout_seconds` (default 120, up to 600; `timeout_ms` is accepted too). Long work goes to background jobs.

## 9. Compaction

The summary is made from the whole history: in chunks sized to the context, each folded into the next. It follows a fixed outline: the request, decisions, files touched, commands and their results, errors, what's left. It may use up to about 3K tokens. The list of files touched is attached again after compaction, and so is the current plan.

## 10. Plan tool

`update_plan` takes the steps with pending, in progress or done. The app shows it live on the run line and `mason` prints it. It survives compaction and Continue.

## 11. MCP

- **Native tools:** each allowed MCP tool is a native function, `mcp__<server>__<tool>`, with the server's own input schema.
- **Servers:** stdio servers stay running for the session, and one that ended is started once more for the next call. HTTPS servers with headers and OAuth (PKCE) can be added, and each new host still asks first.
- **Environment:** a program can get variables of its own (`--env NAME=VALUE` in `mason`, one a line in the form). `${NAME}` is read from yours when the server starts. Lists and questions show the names, never the values.
- **Versions:** Mason offers the newest protocol version it knows (2025-11-25) and goes on with any it knows back to 2024-11-05.
- **Limits:** the timeout is set per server.
- **Import:** `.mcp.json` from the project is offered when found, with each server's program, arguments and environment ([review-fixes.md](review-fixes.md), section 20).

## 12. Hooks

These events can each run a command:

- `PreToolUse`
- `PostToolUse`
- `UserPromptSubmit`
- `Stop`
- `SessionStart`
- `Notification`

The command gets the event as JSON on stdin. It may answer with JSON that allows, denies or adds context. Hooks work at every access level and are configured in `.mason/hooks.json`. They also read the same events from `.claude/settings.json`.

A hook ends at its limit (60 seconds, or its `timeout`) and when you press Stop, with everything it started. What a hook makes of a file that was just edited belongs to the request, like the edit itself.

## 13. Images and documents

`read_file` returns an image as an image when the model declares vision, and a short text note otherwise. PDFs and notebooks come back as text. Requests in the app and in `mason` (`@image.png`, `-i FILE` for `mason exec`) can carry images.

## 14. mason exec

`mason exec` uses the same model as interactive `mason` when `--endpoint` and `--model` are left out. It takes:

- `--plan`, `--edits` or `--auto` for the access level
- `--trust` to trust the folder first. In a folder that isn't trusted, the project's own workflows, hooks, MCP servers and imports are left out, and `leftOut` in the `run.checks` event says so
- `--output-schema FILE` for a final answer that follows the schema
- `-o FILE` to write the final message to a file
- a prompt from stdin

It uses the tools, MCP servers, skills, notes and rules you set up in Mason.

## 15. Model servers on another computer

A model server on the local network can be used when the user adds it explicitly. Settings and `mason` mark it as remote, and API keys are sent only to the host they were entered for: with every request to it, and never on to another address that server points to.
