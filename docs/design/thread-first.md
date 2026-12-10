# Thread-first window

Approved 2026-12-06 (boards 1–4 of https://claude.ai/artifact/3argEqcpbKcoWPu4ytKCHS). This replaces the layout parts of
`run-screen.md`.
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
  All tool steps of a turn fold into one 28 px line: `Worked 1m 12s · created 6 files · ran 1 command · opened a page`;
  expanding it shows today's moments as compact rows.
- **Result card** (one per run that changed files, at the end of the reply): since 2026-12-08 it follows
  [asks.md](asks.md) §3: the pose, the headline and `N files changed +A −D` with the actions at the right, failed checks
  with what was expected and seen, the first three files, and a footer of chips for the checks that ran. No card when
  nothing changed, and no `Try it`.
- **Composer:** 720 px, 14 px radius. Message field, then one row: `+` (attach, Notes, Tools), the access chip
  ([access.md](access.md)), flexible gap, `Shift+Tab to switch`, context as `16k / 32k` (11 px muted), Send (28 px
  accent square). The model is picked from the title bar chip. The Tools chip moves into the `+` menu.

## 3. Review (board 2)

- The side panel opens to the right of the thread (thread shrinks to 520 px, sidebar folds to the rail). Tabs:
  `Changes N`, `Preview`, `Files`; at the right `Undo all`, `Keep all` (primary), close.
- File list (220 px): status per file — not yet decided (grey dot), selected (accent dot), kept (✓), undone (struck
  through) — and `+N`. Foot: `1 kept · 1 undone · 4 to go. Nothing is final until you commit.`
- File header: name, `new file`/`changed`, `Undo file`, `Keep file`, `Open ↗`.
- Diff: each hunk has a header row `<what it is> · lines a–b` with `Undo this part`.
- Clicking a line number opens a comment box under the line: text, `Delete`, `Ask Mason to fix`. Unsent comments ride
  with the next message (`1 comment attached` pill in the composer).
- Footer hint: `Click a line number to comment · J / K next file · Ctrl+Enter keep file`.

## 4. Status at the end (board 4)

Mason runs no checks of its own (agent-loop.md §1), so the card states what changed and nothing about whether it works.

| State | Pose | Headline | Actions |
| --- | --- | --- | --- |
| Keep automatically | ready-to-review | Kept N files | See changes, Undo run |
| Review when done | ready-to-review | Ready to review | Review changes (primary), Keep all, Undo all, Commit… |
| No files changed | — | no card ([asks.md](asks.md) §3) | — |

Both add `Open preview` when the run has a page. The CLI prints the same headline and the changed files.

## 5. When Mason changes files

Now part of the access chip: the "Review changes when done" and "Also commit after each run" switches in its
menu. See [access.md](access.md).

## 6. New session (board 3)

Centred: 88 px pose, `What should we build in <project>?` (26 px semibold), the composer (project picker chip at the left
of its control row), and three suggestion chips under it.
