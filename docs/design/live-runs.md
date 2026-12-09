# Live runs: smooth like Codex and Claude

How a chat reply or an agent run looks while it is happening, in the app and in `mason`, on Windows, macOS and Linux.
Same behaviour and words everywhere. Builds on `thread-first.md` (the finished turn is unchanged).

Reviews on 2026-12-07 (v2.14.0) found the model call streams fine, but every platform holds text back, wipes it,
rebuilds the window per event, and shows tool calls and thinking only after they finish. This spec replaces that.

## The model stream

`ChatModel.complete` (every platform) reports deltas as they arrive, not just text:

- `text(String)`: answer text, also with `<think>…</think>` stripped out of `content` and sent as reasoning.
- `reasoning(String)`: from `reasoning_content` / `reasoning`.
- `toolCallStarted(index, name)`: the moment a tool call's name arrives.
- `toolArgs(index, bytes, lines)`: running size of its arguments (for big writes).

The agent emits `ToolCallStarted` from that, so the row appears while the model is still writing the call, and a
`ModelCallStarted(purpose)` before every model call (step, planning checks, reviewer, repair, compaction), so each
call starts a new text item instead of gluing onto the last.

Secondary calls that today run silently (acceptance planning, digest/compaction, page draft and repair, reviewer,
source edit) stream too, or at least show a named live row with elapsed time.

Fewer round trips before generation: measure once per step and reuse it for planning; cache server identity
(`/v1/models`, `/props`) per run. Today Windows makes 12 calls with the full prompt before each step.

## The live turn: append-only items

The live turn is an ordered list of items, each with a stable id:

| Item | While live | When done |
|---|---|---|
| Thinking | open row `Thinking · 12s` (elapsed ticks every second) over the streamed reasoning; the header folds it | `Thought for 12s`, stays open in place; the finished reply keeps its thinking above it under `Thought` |
| Text | the streamed answer, rendered as Markdown as it arrives | frozen; never replaced |
| Tool | row appears on `ToolCallStarted`: spinner + human label (`Writing index.html · 412 lines`, `Reading app.js`, `Running npm test`) + elapsed; command output tails inside it | same row turns ✓ / ✗ with its result |
| Check | `Checking the request · 6s`, `Opening the page in a browser`, `Having the reviewer read the changes` | ✓ / ✗ row, then the result card |

Rules:

- Never clear text. When a tool starts, the current text item closes and stays. Preamble like "I'll read the file
  first" remains in the thread.
- A finished turn renders the same items from the stored messages and activities, so nothing swaps or jumps when the
  run ends. The folded `Worked …` line (thread-first.md) collapses the items above the answer once the run is done;
  while live they are open.
- Your message appears in the thread immediately on Send (chat and sessions), with the live turn under it. Preparation
  (identity, measuring, compaction) shows as the first live row, `Getting ready · 1s`.

## One activity line

One steady indicator per run: a single small spinner and a phase phrase under the last item — `Thinking`, `Writing`,
`Checking the request`, `Working` — with the whole run's elapsed (`Working · 9s`). It never repeats a row's label or
counts (the row carries those), and each row's own timer counts only its step. Fixed height, mounted for the
whole run (no appearing/disappearing). Phrase changes at most every 500 ms; elapsed uses tabular digits and ticks once
a second. No pose swaps or fades during a run (pose shows on the result card). Sidebar row: one dot, no spinner per
row.

## Rendering

- Coalesce: stream deltas are buffered off the UI thread and flushed to the UI at most once per frame (16–33 ms).
- Append-only Markdown: the text is split into blocks (paragraph, list, heading, fence, table). Closed blocks are
  created once and never rebuilt; only the open tail block is re-parsed per flush. A table lays out when it closes.
- Update by id: only the live turn's rows are added or updated. Never clear and rebuild the thread; finished turns are
  not touched while streaming (memoised / equatable views, kept widgets).
- Separate "stream changed" (live rows only) from "state changed" (structure: header counts, files, review panel).
  Pages that aren't visible don't refresh.
- No work on the UI thread per token: stream parsing, session saves (debounced, background; fsync at run end), diffs
  and file reads all happen off it. Changed-file counts are cached per turn and updated on each saved step.
- Scroll follows the bottom only if you were within 40 px of it; otherwise a `Jump to latest` pill appears.

## `mason` (all three)

- Answer text streams into scrollback line by line as it arrives, with the same Markdown styling per line; only the
  unfinished last line, an open code fence or an open table is held back.
- Thinking: dim status `Thinking 8s`, then one dim line `Thought for 8s`.
- Tool rows print when the call starts (`⠋ Writing index.html · 412 lines`) and are rewritten in place to ✓ / ✗.
  Step messages print as lines when they arrive.
- One status line under the output. Each redraw is one write, wrapped in synchronized output
  (`ESC[?2026h` … `ESC[?2026l`), cursor hidden during a run; redraw only when the text changes, spinner ~8 fps,
  fixed-width time. No zero counters (`Mason caught 0`).
- When output is not a terminal, write the text straight through as it arrives.

## Proof

Each platform adds a stub OpenAI-compatible streaming server test (reasoning, preamble, a large `write_file` call,
Markdown answer with a table, at ~40 tok/s) and checks: first text visible within one flush of arriving; tool row
visible before its arguments finish; preamble still present at the end; no full-thread rebuilds during streaming; CLI
writes the answer incrementally (not one burst at the end).
