# Questions, access and the result card

Approved 2026-12-08 (page "Questions and results", boards Q1–Q4 of
https://claude.ai/artifact/3argEqcpbKcoWPu4ytKCHS). Build it on Windows, macOS, Linux and the CLI in the same pass.
It follows what Claude and Codex do: Mason asks in plain words and the message box offers a few short answers. The
model never sends layout, pictures or previews.

## 1. Answers on the message box (Q2)

The question stays in Mason's reply as plain text. When the model gives short answers, the message box shows them.

**Tool.** `ask_user` keeps `question` and gains two optional fields:

| Field | Rule |
| --- | --- |
| `options` | 2–4 short answers, each a nonblank string of at most 80 characters, no duplicates. Optional. |
| `recommended` | 1-based number of the recommended answer. Optional; only with `options`. |

Tool description (all engines): "Ask the user one question when you cannot continue without their answer (a choice only
they can make, or a missing fact). Give 2–4 short answers in options when the choice has clear answers; mark the one you
suggest with recommended. The request stops and their reply continues it. Do not use it for things you can find out
yourself." Invalid options are a response error the model repairs, like a blank question.

The session keeps the open ask (question, options, recommended) until the next user message; it is saved with the
session so it survives a restart.

**Result.** The call gets a result like any other tool (all engines): "Asked the user. The request stops here; their
reply will come as the next message." The user's answer follows as the next message. Up to 2.38.1 Windows saved a note
in place of the result, and a small model repeated the sentence that went back in its place; sessions saved that way
are read with the note as the result. No call goes back without a result: one whose result was never saved says so in
the result, never in the model's words.

**Panel.** While the session waits on an ask with options, the panel sits on top of the message box, same width
(720 px), 14 px radius, 1 px accent-tinted border:

- Header row: listening pose (30 × 26), the title 14 px semibold (the question when it is at most 90 characters, else
  `Mason is asking`), flexible gap, `✕` (closes the panel; the normal message box is there to type in).
- One 40 px row per answer: the number (11 px mono, muted; accent on the highlighted row), the answer 14 px medium,
  and ` · recommended` 12 px muted on the recommended one. The highlighted row (first or recommended, then arrow keys)
  has a light fill and a `→` at the right.
- A hairline, then `Or answer in your own words…` as a text field, and at the right `1–N or Enter` (12 px muted).
- Keys: 1–N picks, ↑/↓ moves, Enter sends the highlighted answer (or the typed text when the field has text), Esc
  closes the panel.

Picking an answer sends it as the user's next message, exactly as if typed, and the run continues. The panel goes away
as soon as a message is sent. Without options nothing new is shown: the reply asks in words as today.

**While you write.** The panel never takes the keyboard from a message that is being written. On Windows the answers stand
in the box's place, so the box stays while it holds text or the keyboard, and a line over it says `NAME has a question.` with
`Show it`. The answers come up, with the keyboard, when you open the session, choose `Show it`, or when the run ends there
with the box empty.

## 2. Access asked the same way (Q1)

**Tool.** `request_access` with one field, `reason` (nonblank, at most 300 characters): what the request needs to
change and why. It is offered only in a project session at Plan. Description: "The access level is Plan, so you cannot
change files or run commands. When the request needs that, call this with a short reason. The request stops; the user
picks a level and their choice continues it." Plan refusals of edit and command tools now say: "Plan doesn't change
files. If the request needs changes, call request_access with the reason." (`…doesn't run commands…` for commands).
The prompt line for Plan says the same.

The run stops like `ask_user` (ending `question`, "Waiting for your answer"); the reason is added to the reply.

**Panel.** Same component as section 1 with fixed rows:

- Pose: awaiting-approval. Title `Let Mason change files?`; at the right before `✕`, `Now: Plan` (12 px muted).
- Rows: `Edit files` · recommended · still asks before commands; `Ask before changes` · you OK each one; `Auto` ·
  sandboxed to this project; `Stay in Plan` · describe it instead.
- Hint: `1–4 or Enter · sets the access chip`.

Choosing 1–3 sets the session's access level (the chip changes) and sends `Access is now <level>. Go ahead.`; choosing
4 sends `Stay in Plan: describe it instead, without changing files.` Typed text is sent as is, level unchanged.

## 3. The result card (Q3)

Only when the run changed files.

- **No files changed: no card.** The reply ends the turn.
- **No checks.** Mason plans and runs none (agent-loop.md §1), so the card has no check rows, no passed or failed
  counts, no Expected / Saw, and no `Fix it` or `Review anyway`.
- **Header:** the 28 px pose, the headline, and `N files changed +A −D`. Headlines: `Ready to review`, `Kept N files`.
- **Files:** the first 3 changed files (12 px mono path and `+A` green), then `N more files` which opens the Changes
  panel.
- **Actions:** `Review changes`/`Keep all`/`Undo all`/`Commit…`, or `See changes`/`Undo run` when changes are kept
  automatically, plus `Open preview` when the run has a page.

## 4. When each shows (Q4)

| Moment | What shows |
| --- | --- |
| Before it starts | Questions: answers on the message box when the model gives them |
| When the step needs more than Plan | The access panel |
| While it works | No card; steps fold into `Worked …` |
| At the end | The changes card, or nothing |

While a session waits on an ask, or its run waits for your OK, the sidebar row shows a `Needs you` pill (10 px semibold,
accent tint) instead of the review dot.

## 5. CLI

- `ask_user` with options prints the question, then `  1  <answer>` lines (` · recommended` dim) and reads the reply:
  a number picks that answer, anything else is sent as typed.
- `request_access` prints the reason and the four access answers the same way; 1–3 sets the level (as `/access`) and
  continues.
- The result text follows section 3: no output for an unchanged run, no try/not-run lines.
