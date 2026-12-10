# Run screen: result card, status strip, request box

Approved 2026-11-28. This is the spec: build to it on Windows, macOS and Linux, and give the CLI the text version.
After building, capture each app and compare with this page before calling it done.

## 1. Result card (end of a run)

The card lists the files a run changed, with Review, Keep and Undo. Its layout is in [asks.md](asks.md) §3 and its
states in [thread-first.md](thread-first.md) §4. Mason shows no checks: it plans and runs none (agent-loop.md §1).

## 2. Status strip (above the request box)

One line: a state pill (Working, Needs a look, Done, Stopped, Failed) then the reason, 13 px secondary, ellipsised to one line.
The full reason is in the tooltip, so the long message is not repeated.
The Notes tab sits at the right end of this line and never overlaps the text.

## 3. Request box

- Message field, then one control row, then a quiet footer.
- Control row: Build/Ask segmented control, model picker, Access chip, Tools chip, then a flexible gap,
  then Background and Send at the right. Every control is 32 px high with the same border, radius, font size (13 px)
  and weight; icons 14 px. Send is the accent-filled one; Background is secondary with a branch icon.
  Background's tooltip carries "Works in its own copy of the project (a worktree). You review and apply its changes when
  it's done." (the separate caption line is removed).
- Footer (12 px muted): "Enter to send · Ctrl+Shift+Enter in the background" (⌘ on macOS) at the left; at the right
  "Context", a 70 × 4 px bar, and "5.4k / 32k". The Mason caught · checks · tok/s summary moves to the status strip and
  checks card.
- Under 640 px wide: the four choices fold into an even 2 × 2 grid of equal cells, and Background + Send sit on their own
  right-aligned row below. Send is never clipped.

## CLI

The CLI prints the same headline as the card, then the changed files.
