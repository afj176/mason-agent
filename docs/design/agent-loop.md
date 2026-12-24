# Agent loop: the model decides, Mason stays out of the way

Like Codex and Claude Code, the model decides what to do and when it is done. Mason reports facts back and never forces extra work. This holds on Windows, macOS and Linux, in the app and in `mason`.

## 1. Finishing

- A finished answer is accepted, with or without file changes. A question gets an answer in every mode.
- An exit code is information for the model. A failed command never holds a run open or changes how the run ends.
- Only the model ends a run, or Stop, or a limit.
- Mason plans and runs no checks of its own: no acceptance checks derived from the request, no scenario file, no automatic test run. The model verifies its work with its tools (a build, the tests, a page in the browser), as in Codex and Claude Code.

## 2. After the model is done

- Results the language servers already have are passed to the model.
- The project's own hooks and verify workflow run when it has them and the user trusted the folder. A workflow that runs commands asks like any other command (`review-fixes.md`, section 4).
- A review uses the model in use. There is no separate reviewer model.
- All of these together hand the work back to the model at most once.
- The prompt never asks for tests the user didn't request.

## 3. A system message that doesn't change

The system message holds the instructions, the tool rules and the project instructions. It stays the same for the whole session. What changes per request goes at the start of that request's user message:

- the repository map
- the file listing
- the plan
- notes
- milestones

That way a follow-up only processes the new message.

## 4. Native tools everywhere

Every OpenAI-compatible server gets `tools[]`, with several calls per response. That covers llama.cpp, Ollama, LM Studio and vLLM. Mason falls back to the JSON format only when the server rejects `tools`. Sampling settings are the model's and the server's own unless the user sets them.

## 5. A lean prompt

- In native mode the tools are described once, in `tools[]`.
- Sandbox, platform and browser-check text is included only when it applies: the sandbox text at Auto, and the browser-check text when the request is about a page.
- A tool result is the plain result, with the exit code for commands.

## 6. No hidden limits

The model is never refused for the length of the text it writes beside a tool call or in its answer. A long text is shortened for display only.

## 7. Steering

A message sent while the model works is added before the next model call, without cancelling what is running. Stop cancels.

## 8. Time

There is no time limit by default; Settings can set one. Time spent waiting for the user never counts.

## 9. Cheap bookkeeping

- **Undo snapshots:** in a git repository they come from git. Outside one, the project's files are listed, and only those whose size or time changed since the last snapshot are read. A snapshot also notes what the ignore rules hide, and in a repository the commit that was current ([review-fixes.md](review-fixes.md), sections 2 and 3).
- **Knowing what the model has read:** that carries across requests in a session. It is reset for a file only when the file changed outside the model's own tools.
- **No automatic page checks:** writing an HTML file does not start a browser check by itself.

## 10. Commits

**Also commit after each run** commits:

- the files the run changed, including files its commands changed
- never unrelated edits the user made meanwhile
- nothing of a file that held other uncommitted changes: it stays out and is named

What the request changed before a pause is in the commit too. The message is a short summary of what changed, written from the run's own answer and file list. A project that is a folder inside a repository is committed too, with only its own files. The user's git settings are respected, signing and hooks included, from the global or the computer's settings and never from the project's. What a hook makes of the run's files is in the commit. What became of the commit stands after the run's result. The rules and words are in [review-fixes.md](review-fixes.md), section 3.

## 11. The answer is the answer

The model's final message is what the user gets, always. A status ("Needs verification", "Blocked") is shown next to it and never replaces it.

## 12. Nobody to ask

In `mason exec`, and in a scheduled or background run with no one watching, a question gets this reply: "No one can answer during this run; decide yourself and say what you assumed." The run then carries on. Within one run, a "no" is remembered for that host, for exactly that command and for exactly that edit, so a tool that keeps retrying doesn't get asked about again. Any message from the user clears it (`review-fixes.md`, section 8).

## 13. Sandbox hints only for real sandbox refusals

The note that offers to run a command outside the sandbox is added only when the sandbox reported a refusal for that command. An ordinary failure, such as a failing test or a missing command, gets no such note. A sandbox that cannot start at all counts as a sandbox refusal too, so the note is added. Examples are bubblewrap missing or user namespaces forbidden. Windows has no command sandbox, so the note never appears there.

## 14. Commands

`run_shell` needs only `command`; `directory` and `timeout_seconds` are optional. The approval shows the real time limit.

## 15. Tools that don't change

The tool list is the start of every prompt, so it stays byte-for-byte the same for the whole run. A tool's schema never depends on the project's current state, such as whether a subfolder exists. Changing it would make the model's server reread the whole prompt.

## 16. Reasoning is not sent back

The model's reasoning is shown to the user and kept in the session, but it is not sent back to the model on later steps. Only the text and tool calls go back. A model that thinks for 20,000 tokens would otherwise fill the context in a few steps and force compaction after every turn.

## 17. When compaction fails

A failed compaction never ends the run with a half-finished line as the answer. Mason retries with a smaller summary; an empty one is asked for once more. If that also fails, the run goes on with the whole conversation while it fits, and otherwise with the newest steps that fit. The run ends only when the model says it is done. When the model's closing summary is incomplete, Mason keeps the work and the last complete answer, and says the summary was cut short. The run does not end as Failed for that. Stopping a compaction leaves the conversation as it was, and Mason says so.
