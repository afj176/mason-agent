# Run screen: checks card, status strip, request box

Approved 2026-11-28. This is the spec: build to it on Windows, macOS and Linux, and give the CLI the text version.
After building, capture each app and compare with this page before calling it done.

## 1. Checks card (end of a run, Workbench view)

Header, left to right:

- A 56 px rounded tile with one icon whose colour follows the state (not a celebrating pose when the run needs a look).
- Headline, 20 px semibold, then one 13 px secondary line.
- Right-aligned pills: `N passed` (success tint), `N failed` (danger tint, only when > 0), `Mason caught N` (accent tint, only when > 0).

| State | Icon | Headline | Second line |
| --- | --- | --- | --- |
| All ran and passed, run completed | check in circle, success | All N checks passed | How they were checked, e.g. "In Edge at phone and desktop width" |
| Passed but the run needs verification | eye-check, warning | Works, but take a look | N checks passed · the reason in one short clause |
| Some failed | x in circle, danger | N of M checks failed | The first failure's sentence |
| Still running | spinner | Checking… | N of M done |
| None ran | dashed circle, muted | Checks didn't run | Why, in one clause |

Body: rows grouped under the part of the request they belong to (the plan's units). A group label is 12 px secondary.
Each row is a three-column grid (22 px icon · text · trailing link), separated by hairlines:

- Icon: passed = check-circle (success), looked at by a model = photo-check (success), failed = x-circle (danger),
  not checked automatically = dashed circle (muted), still to run = clock (muted).
- Line 1 (14 px): what was checked, as a sentence. Heading reads “About” · Page says “Made with Mason” ·
  Clicking “Add” shows “1 item” · about.html contains “ready” · The checkout tests pass · Canvas draws the scene.
- Line 2 (12 px secondary): how. "Opened about.html in Edge · phone and desktop width" · "Gemma 4 looked at the page" ·
  "Read about.html" · "Ran the project's tests" · "No automatic check for this".
- A failure adds an Expected / Saw pair (12 px, 70 px label column) under line 2. "Saw" is in plain words:
  "Not on the page after 2 seconds", "Cart is empty", never "Timeout 2200ms exceeded".
- Trailing link (12 px muted): Details (file · browser and version · widths), or See screenshot for a model's look.

Never shown: check kinds (browser_heading), hashes, requirement IDs, revisions, raw exception text.
Duplicate rows (same sentence, same status, same group) show once.
Checks replaced by a later request sit behind "Show replaced checks (N)", muted, with "Replaced by a later request".

Actions under the list: Review changes (N) as the one primary button, Open preview as secondary, the replaced link as text.

## 2. Status strip (above the request box)

One line: a state pill (Working, Needs a look, Done, Stopped, Failed) then the reason, 13 px secondary, ellipsised to one line.
The full reason is in the tooltip and in the checks card, so the long message is not repeated in three places.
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

The CLI's checks list uses the same sentences: one line per check with ✓ / ✗ / ◌ / 👁 replaced by ASCII-safe marks
(`✓`, `✗`, `·` for not checked, `◉` for looked at), the how-line indented beneath, Expected / Saw for failures, grouped
under the request part. Same headline wording as the card.
