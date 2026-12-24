# Steps in the thread, Changes by run, Rewind

Approved 2026-12-07 (boards S1–S4, page "Steps and rewind" of https://claude.ai/artifact/3argEqcpbKcoWPu4ytKCHS).
The user: "we should do more of what they do and we can stop trying to be unique" (they = Codex and Claude).
Board 4 of `thread-first.md` already folded Moments into the "Worked …" line and the result card; this finishes it.
Ship on Windows, macOS, Linux and every CLI in the same pass.

## 1. No Moments feed (S4)

Remove, on every platform:

- The Moments feed and its step detail page (Windows `MainWindow.LiveViewer.cs` feed, macOS `Moments.swift` feed +
  `LiveViewer.swift`, Linux `activity_panel.cpp`). Keep any per-kind detail renderers (diff, command output, reads)
  and reuse them for §2.
- "Moments history" in the ⋯ menu and the command palette; "Show Moments" (⌥⌘V on Mac, Ctrl+Alt+V on Linux);
  the Moments tab in the side panel; "Open in Moments" on the result card (it says "Review changes").
- The end-of-run card, the "You asked" lines, the "made so far" chips and the caught-problem rows of the feed.
  A problem Mason caught shows as a check row on the result card.
- Dead code such as Windows `activityButton`.

The side panel opens on **Changes** by default. A saved panel value of `moments`/`moment`/`activity` (Mac `panel`,
Linux `panel_`, Windows a `CodeTab` of Kind `"activity"`) loads as Changes / closed. No session data changes:
turns, activities, changes and snapshots stay as they are.

A background run's "view" opens that run's own thread (read-only while it runs).

## 2. Steps open in place (S1)

The "Worked 1m 12s · created 6 files · ran 1 command · checked in a browser" line stays (live-runs.md rules).
Opened, it lists one row per step (the existing scenes/grouping: consecutive reads form one row, etc.):
chevron · kind glyph · label · detail on the right (file names, `+19`, `Finished · 2.1s`, `5 pages · 12 clicks
tried · no errors`). Each row opens **in place** under itself:

- File created/edited: the first ~4–8 diff lines, then a footer "N more lines · Open in Changes" (opens the
  Changes panel on that file).
- Command: its output in a dark terminal box (the command line first, last ~12 lines, exit status).
- Reads: the file list. Browser check: pages, clicks, errors found.

⋯ menu gains **Show full step details** (a checkbox, per app, persisted): on, every step row opens with its full
output, live as it streams; off (default), one line each. The ⋯ menu is: Rename · Notes · — · Show full step
details · — · Session settings · Delete session.

## 3. Changes: This run · Whole session · Not committed (S2)

Under the panel tabs, a segmented control: **This run** (default when a run just finished: the files the latest
request changed), **Whole session** (every change in the session, as today), **Not committed** (git working tree
vs HEAD, when the project is a git repo; hidden otherwise). Beside it a caption: `From “<first ~40 chars of the
request>…” · N files`. The header buttons follow the filter: "Undo these" / "Keep these" in This run,
"Undo all" / "Keep all" otherwise. The file list footer says what is outside the filter
("The 6 files from the first run were kept earlier — see them under Whole session.").

## 4. Rewind to here (S3)

Each of your messages shows, on hover/focus, small actions under the bubble: **Copy · Edit · Rewind to here**.
Rewind opens a dialog:

- Title "Rewind to before this message?", line `“<request…>” and everything after it.`
- Three choices (radio): **Files and conversation** (default) "Undo N files and remove M replies" ·
  **Files only** "Keep the conversation, put the files back" · **Conversation only** "Keep the files as they are now".
- Chips of the files that change with their −/+ counts.
- "Your message goes back in the box so you can change it and send again. Files you edited yourself since then are
  left alone."
- Cancel · **Rewind**.

Files: undo that request and every later one, the newest first, each with the same snapshot restore and conflict rule
as Undo run (what you changed between two requests stays, and is named; a file you saved while a request worked goes back
to that version, never past it; `review-fixes.md`, section 2). Conversation:
remove that turn and every later turn/message from the session (model context too) and put the request text in the
composer. The cut is at the place the request kept for its messages (`review-fixes.md`, section 15). When that place
can't be found, in a session an earlier Mason saved, the conversation stays as it is, Mason says why, and only its
files can be put back. Not while a run is active ("Stop the run first"; on Windows it can be pressed and says so). Esc Esc in an empty composer opens a
picker of your messages (newest first) that leads to the same dialog. Composer hint: "Esc Esc to rewind".

Undo run / Redo on the result card keep working (they are rewind of the latest run, files only).

## 5. Command line

Steps already print inline. Add **`/rewind`** (and Esc Esc on an empty prompt) to every `mason`:

```
› /rewind
  1  Lets build a 5 page website…      6 files
› 2  Make the atmosphere slider bigger…  2 files
  3  Also make the reset button green    1 file
  Enter: files and conversation · f: files · c: conversation
```

Arrow keys pick, Enter/f/c confirm, Esc cancels. Non-tty: `/rewind N [files|conversation|both]`. After it, the
request text is put back on the prompt line. `/undo` and `/redo` stay.

## Proof

Unit tests per platform: rewind files-only / conversation-only / both on a 3-turn fixture session (files back, turns
removed, conflicts kept), the filter sets for Changes, and loading a session saved with the Moments panel. Screenshots
of S1–S3 states compared with the boards.
