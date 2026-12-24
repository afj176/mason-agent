# Run fixes: thoughts, steering, context, vision, view_design, starting a design

Status: approved by the user on 2026-12-11 as items 1–6. Found in a real run: "lets design a bubblegum machine
website" with Qwen4-35B-A3B (UD-IQ1_S) on an RTX 5090 Laptop GPU (24 GiB) in Mason 2.29.0 on Windows. That run
compacted 10 times, answered a steer late, and spent about 30 steps on `view_design` problems.

All six land on Windows, macOS and Linux, for the app and the `mason` CLI where it applies, with the same behaviour and
words.

## 1. Thoughts start folded

Codex and Claude show a one-line "Thought for 12s" header that you open by clicking.

- While the model thinks, the live row reads `Thinking · 12s`, with the chevron pointing right and the text hidden.
  When it ends, the row reads `Thought for 12s`, still folded.
- Clicking the header opens the thinking, and clicking again folds it. That choice lasts for that row until the
  thread is rebuilt.
- Applies to Code sessions and Chat, live and finished.
- The CLI keeps its current behaviour.

## 2. A message sent during a run shows at once

Today a steer (a message sent while a run works) waits in `PendingInput`. It appears in the thread only when the
engine hands it to the model at the next step. When a compaction is running, that next step comes much later.

- On Send, the message appears in the thread at once as the user's bubble. Under it, in the caption style, it reads
  `Mason reads this at its next step`. The caption goes away once the model has been given the message.
- If the run ends before the model is given it, the message becomes the next request, as follow-ups do today. The
  caption then goes away.
- The engine hands steers to the model at the first model call after the current tool or compaction finishes. That
  is already the rule; the visible part is what's new.
- CLI: a line typed during a run prints at once as `› your text` with `(Mason reads this at its next step)` dimmed after
  it.

## 3. Context: use the size the model declares, and compact like Codex and Claude

**Why 32K.** The GGUF declares `qwen4exp.context_length = 1048576`. Mason has memory estimates only for a fixed list
of architectures (`qwen35`, `llama`, `qwen3moe`, …). For any other architecture nothing is "known to fit", so the
suggestion falls to the floor (32K). The model never got more, although 32K used only 9.9 GiB of 24 GiB.

**Rule (general, no architecture list):**
- **Suggested context.** Suggest the largest size up to `SuggestedMax` (131072) and the declared capacity that is:
  - known to fit from Mason's record; else
  - estimated to fit; else, when the architecture has no estimate,
  - the largest size not yet recorded as failing to start or running out of room.
  Then measure it when it starts, as Mason already records starts.
- **Start failure.** If a start fails for memory (out-of-memory / failed to allocate in the runtime log), record the
  failure at that size and start again at half the size, down to 32K. Then say so:
  `Started at 64K: 128K did not fit in the graphics card's memory.`
- **KV estimate for any architecture.** Estimate the context memory for any architecture from the header fields that
  exist: `block_count`, `attention.head_count_kv`, `attention.key_length` / `value_length` (or `embedding_length` /
  `head_count`), and recurrent or SSM layers that keep no per-token cache. If the fields are missing, there is no
  estimate, and the measured rule above applies.
- Keep the existing list's formulas where they are more exact; the list must no longer decide whether a model can
  have more than 32K.
- **Existing records.** A model whose only recorded size is 32K must still be offered larger sizes. A recorded start
  at 32K says 32K fits, not that more does not.

**Compaction, like Codex and Claude Code.** Both compact only when the context is nearly full: Claude Code first
clears old tool results, then writes a summary and keeps going; Codex writes a handoff summary and keeps your recent
messages. Mason starts at 75% of the loaded context on every platform (`review-fixes.md`, section 9). Before it asks the
model for a summary:

1. Clear old tool results:
   - replace the output of each tool result older than the last 8 tool results, and longer than 300 characters, with
     `[Cleared to save room: read_file design/home.html, 412 lines. Run it again if you need it.]`, naming the tool
     and its main argument;
   - edits and writes keep their one-line result;
   - your own messages, the model's words and the plan are never cleared.
2. If that brings the prompt under 60% of the window, stop there. No summary call, and the thread shows
   `Cleared old tool results to make room`.
3. Otherwise compact as today (summary plus kept recent turns). The thread shows the existing compaction line.
4. If there is still no room, clear the results further and, when the newest alone is too long, leave out its middle
   (`review-fixes.md`, section 9).

Record cleared-only and summary compactions separately in the model record.

## 4. Vision: load the projector that sits one folder up

Hugging Face repos often keep one `mmproj-F16.gguf` at the repo root, with each quant in its own folder
(`UD-IQ1_S/…-00001-of-00002.gguf`).

- Mason looks for the projector beside the weights, as today. When there is none and the weights sit in a subfolder
  of a Hugging Face snapshot (or of a folder with one model's quants), it also looks in the parent folder, generic
  names only (`mmproj.gguf`, `mmproj-F16.gguf`, `mmproj-BF16.gguf`, `mmproj-F32.gguf`, `mmproj-model-…`) or names
  that share the model's stem.
- A started model with a projector can read pictures. `view_design`, `browse_page` screenshots and attachments then
  send pictures, and the model's declared abilities show it.
- When Mason downloads a model from a repo whose pipeline tag is `image-text-to-text`, it also downloads the projector
  (F16, else BF16, else F32).

## 5. `view_design` fixes

1. **Overflow counts only what shows.**
   - An element is past the frame only if the part of it you can see is past the frame.
   - Its box is cut by every ancestor with `overflow: hidden | clip | auto | scroll` (and by `clip-path: inset`) first.
   - Elements with `visibility: hidden`, `display: none` or `opacity: 0`, and boxes with no size, never count.
   - The decorative dot in the run (cut off by its section's `overflow: hidden`) must not be reported.
2. **`region` looks at that region.**
   - The picture is cropped to the element's box.
   - "What it shows" lists only that element and what is inside it, with the element's own size and position first.
   - When the selector matches nothing: `No element matches .hero__machine. Looked at the whole frame.`
3. **Local files load, however they are referenced.**
   - `@import`, `url()` in CSS, `<link>`, fonts and pictures from the frame's own origin load.
   - Only requests leaving the frame's origin are blocked and listed as `Blocked: …`.
   - The frame's own origin is never listed as blocked.
4. **Hidden elements in the description.** "What it shows" includes `aria-hidden` decoration when it has a visible box.
   It is marked `(decoration)`, so the model does not think a drawn picture is missing.

## 6. Starting a design: ask first, and a visible way in

**Ask first (the `design` skill).** Claude asks a few short questions before it designs something new. Add to the
skill, before its other text:

> When the request is a new design and does not already say who it is for, how it should feel, and which pages or
> screens to draw, ask first: one short message with two or three questions, each with offered answers (use the ask
> tool). For example: who it is for; the look (offer three directions in a few words each, such as "bright and
> playful", "clean and calm", "bold and editorial"); which pages or screens. If the user says to just go, or the
> request already answers these, start drawing. Draw the first frame early so the user sees it in the Design tab.

**A way in.**
- **New session.** In the empty state of a new Code session, a suggestion row `Start a design`. It sets the message
  box to `Design ` with the cursor after it, and the placeholder `a page, a screen, an app or a logo`. The request is
  marked as design work, so the `design` skill and `view_design` are offered from the first step.
- **Empty Design tab.** The Design tab with no frames shows `Start a design` (the primary button) beside
  `Make a design system`. It does the same thing.
- **CLI.** `/design new` sets the line to `Design ` the same way. Add it to the `/design` help row:
  `/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html`.
- **The Design tab opens on the first frame.** When a run writes its first frame, the side panel opens on the Design
  tab with that frame (spec §4.7). Verify it on each platform.

## Checks

Each platform adds tests for:
- thoughts folded by default;
- a steer shown at once and its caption cleared when given to the model;
- the context suggestion for an architecture with no estimate (offers more than 32K; steps down after a recorded
  failure);
- the KV estimate from header fields;
- clearing old tool results (the line, the 60% stop, what is never cleared);
- the projector found one folder up;
- the overflow clipping, the region description and the `@import` load (with a browser);
- the design skill text;
- `Start a design` filling the message box;
- `/design new`.
