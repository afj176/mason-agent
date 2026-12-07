# Thread-first window

Approved 2026-12-06 (boards 1–4 of https://claude.ai/artifact/3argEqcpbKcoWPu4ytKCHS). This replaces the layout parts of
`run-screen.md`; its wording rules for checks (plain sentences, no check kinds, hashes or raw errors) still hold.
Build it on Windows, macOS and Linux in the same pass. After building, capture each app next to the boards and fix the
differences before calling it done.

## Sizes (board 4)

| Thing | Size |
| --- | --- |
| Interface text | 13 px; chat text 14 px, line height 1.6 |
| Session title | 14 px semibold, in a 48 px header bar |
| Buttons, chips, segmented controls | 28 px high (30 px in toolbars), 6 px radius, 12–13 px text |
| List rows (sidebar, file list, check rows) | 30 px, one line |
| Mascot | 20 px in the title bar, 28 px in the result card, 88 px only on empty screens; nowhere else |
| Cards | white (theme surface), 1 px hairline, 12 px radius, 12–14 px padding; no tinted fills |
| Accent | one main button per screen, links, the send button, the selected-session dot. Nothing else |

## 1. Window

- **Title bar (40 px):** app icon 20 px, `Mason Agent`, flexible gap, the model chip (dot + `<model> · local` or the
  connection name), window buttons. No search box and no top tabs.
- **Sidebar (252 px, collapsible to a 52 px rail):** `New session` (Ctrl+N), `Search`, `Models`; then one group per project
  (11 px caps label) listing its sessions, newest first, 30 px rows, the current one highlighted, a dot on sessions with
  something to review; at the bottom `Add project` and `Settings`. Chats (Ask sessions with no project) are listed under
  `Chats`.
- What opens where: a session opens in the centre; a chat (today's Chat library) opens in the centre with the same
  thread column and composer look (Ask only, no result card); `Models` opens today's Models page in the centre (its
  redesign comes later; only its outer padding and header follow these sizes); `Settings` opens today's settings.
  `Search` opens today's title-bar search as a centred palette (Ctrl+K).
- Removed: Code/Chat/Models tabs, Projects/Files tabs, the project dropdown, the Repository button,
  Workbench/Review/Viewer, the Moments link and feed, the status strip with the large pose.

## 2. Session (board 1)

- **Header (48 px):** session title, `<project> · <branch>` muted, flexible gap, `Changes +N` button (opens the panel on
  Changes), `Preview` button, `⋯` menu (rename, Moments history, Notes, settings, delete).
- **Thread:** one centred column, 720 px max. The request is a right-aligned bubble. Mason's reply is plain text.
  All tool steps of a turn fold into one 28 px line: `Worked 1m 12s · created 6 files · ran 1 command · checked in a browser`;
  expanding it shows today's moments as compact rows.
- **Result card** (one per run, at the end of the reply): header row with the 28 px pose for the state, the headline
  (14 px semibold), the count line, and `N files +A −D` at the right. Check rows: 16 px status dot, the sentence, and how
  it was checked muted at the right (`browser`, `12 clicks tried`) or a `Try it` link. Footer: the actions for the state
  (section 4).
- **Composer:** 720 px, 14 px radius. Message field, then one row: `+` (attach, Notes), Build/Ask segmented, the
  `When Mason changes files` chip, flexible gap, context as `16k / 32k` (11 px muted), Send (28 px accent square).
  The model is picked from the title bar chip. Access and Tools chips move into the `+` menu.

## 3. Review (board 2)

- The side panel opens to the right of the thread (thread shrinks to 520 px, sidebar folds to the rail). Tabs:
  `Changes N`, `Preview`, `Files`; at the right `Undo all`, `Keep all` (primary), close.
- File list (220 px): status per file — not yet decided (grey dot), selected (accent dot), kept (✓), undone (struck
  through) — and `+N`. Foot: `1 kept · 1 undone · 4 to go. Nothing is final until you commit.`
- File header: name, `new file`/`changed`, `Undo file`, `Keep file`, `Open ↗`.
- Diff: each hunk has a header row `<what it is> · lines a–b` with `Undo this part`.
- Clicking a line number opens a comment box under the line: text, `Delete`, `Ask Mason to fix`. Unsent comments ride
  with the next message (`1 comment attached` pill in the composer).
- `For you to try` items in the thread get `Open preview`, `Looks right`, `Not quite…` (puts the item in the composer).
- Footer hint: `Click a line number to comment · J / K next file · Ctrl+Enter keep file`.

## 4. Honest status (board 4)

The headline comes only from the checks, never from the model saying it is done. A requirement with no automatic check
is **for you to try**: it never counts as failed and never produces "0 passed".

| State | Pose | Headline | Count line | Actions |
| --- | --- | --- | --- | --- |
| Keep automatically, nothing failed | ready-to-review | Kept N files | `A checked · B for you to try` | See changes, Undo run |
| Review when done, nothing failed | ready-to-review | Ready to review | `A checked · B for you to try` | Review changes (primary), Keep all, Undo all, Commit… |
| Something failed | needs-attention | N check(s) failed | `A passed` | Fix it (primary), Review anyway; failure rows show what was expected and what was seen |
| No checks could run | running-checks | Couldn't check this one | `<reason> · B for you to try` | Open preview |
| No files changed | connected | Nothing changed | — | — |

### Engine rules behind it (all three engines + CLI)

- Requirement checks of kind `unverified` are **for you to try**: never failed, never `Needs verification` on their own.
  A run whose only open items are for-you-to-try ends **Completed**, not `Needs verification`, and skips the repair
  hand-back as today.
- Mason's own page checks count. Each passing `check_page` (and other browser checks the agent ran on a project page)
  during the turn becomes a **checked** row on the card: `<page> opens with no errors` · how `browser`, or
  `Clicking “<x>” works` · `<n> clicks tried`. One row per page, newest result wins; a failing one is a failed row.
  These rows count in `A checked` and in the headline.
- The detail text `N/M feature checks passed.` is no longer user-facing; the headline and count line are built from the
  rows. Fix `Reason`/`StatusLine` so neither ever shows `0/5 …` raw.
- `verify_acceptance` reads as `Checked the request` in Moments, not `Ran verify acceptance`.
- CLI: the same headline and count line, then the rows as text.

### Keeping and undoing (all three engines)

New engine operations beside today's whole-request undo, with the same "changed since" safety (a file edited by the user
after Mason is a conflict and is left alone, with a plain message):
- `Keep(file)` / `KeepAll()` — marks the change decided; nothing on disk changes.
- `Undo(file)` — puts the file back as it was before this session (deletes a file Mason created).
- `UndoPart(file, hunk)` — reverts one hunk of the current diff.
- `UndoRun(turn)` — the existing request-level undo, named for the card.
Decisions are saved with the session. `Nothing is final until you commit` — Commit uses the existing delivery flow.

## 5. When Mason changes files (board 3)

Composer chip and menu, per session, default from Settings:

- **Ask before each edit** — you approve every file before it is written.
- **Review when done** — edits land, then you keep or undo each file.
- **Keep automatically** — no review step; every run can be undone from its card (`Undo run`).
- Switch: **Also commit after each run** (off by default).

Mapping: `Ask before each edit` = today's review-edits permission. `Review when done` and `Keep automatically` both let
edits land under the session's Access mode; they differ only in what the result card offers and whether the session
gets the "something to review" dot. CLI: `/changes ask|review|keep` and `/changes commit on|off`.

## 6. New session (board 3)

Centred: 88 px pose, `What should we build in <project>?` (26 px semibold), the composer (project picker chip at the left
of its control row), and three suggestion chips under it.
