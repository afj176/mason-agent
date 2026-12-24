# Mason Design, round 2: live, checked, and as good as the frontier tools

Status: approved 2026-12-11 with boards F–N (https://claude.ai/artifact/Wxyhv2enScZQ38DVdpoTEB). The boards are the
spec for layout; where a board adds detail (toolbar order Select · Comment · Edit text · Draw · Knobs · Variants, History at the right) it is binding. It builds on `design-tools.md` (shipped in 2.29.0) and `run-fixes.md` (2.30.0).
Parity: Windows, macOS and Linux, app and `mason` CLI, in one change.

What the user asked for first: **see the design happening.** While Mason draws, the Design tab is open beside the
conversation, and the frame visibly grows. You always know a design is under way, as in Claude's side-by-side
design view.

Research basis (2026-12-11):
- Claude Design: canvas beside chat, comments, Tweaks, direct edits, design system from the repo with keep/reject.
- Claude Code desktop: autoVerify with screenshots before it ends a turn; select an element and give feedback.
- Codex app: Annotate + Adjust in its browser; the reference screenshot is the source of truth; compare current vs
  reference.
- v0 design mode: pending edits, before/after, Apply as one version.
- Lovable and Bolt: select modes, drawn annotations, batched visual edits.
- Google Stitch: canvas of iterations, linked screens with Play, DESIGN.md as an open format.

## 0. Live design, side by side (board F)

**Layout.**
- A run that writes its first frame opens the side panel on the Design tab at once. Today this happens when the frame
  is first saved; now it happens when its first bytes stream (§9.1 `Drawing`).
- If the window is narrower than 1200 px, the side panel takes half of it.
- The tab opens even if the user had closed the panel earlier in this session, but only once per request.
- If the user then closes the panel, it stays closed for the rest of that request.

**Frame while drawing.**
- The frame being written shows on the canvas as it streams. It redraws at most every 250 ms, from the part written
  so far, cut at its last whole tag.
- It has a thin accent outline and a moving progress bar along its top edge.
- A label in the frame's caption reads `Drawing home.html · 212 lines`.
- The canvas scrolls to keep the growing frame in view, unless the user scrolls the canvas themselves.
- While the part written so far shows nothing yet (only the head and styles), the frame shows a centred muted note
  `Writing the styles · 34 lines` (in the thread thumbnail too), so it never looks blank or stuck.

**Thread.**
- The live row reads `Drawing home.html · 212 lines`, with a small live thumbnail of the frame (96×60, also redrawn
  every 250 ms).
- Clicking the row focuses that frame in the Design tab.
- When the run finishes the frame, the row becomes `Drew home.html`.

**Tab.**
- The tab label shows a pulsing dot while Mason draws: `Design ● 3`.

**A brand-new project (no `design/` yet)** works exactly the same. The first write creates the folder, and the
watcher and live state start for it. This was the user's case and must be tested.

**CLI.**
- While a frame streams, the status line reads `Drawing home.html · 212 lines`.
- When it is done, the CLI prints the Drew line with its PNG, as today.
- After the first frame, it prints once: `See it live: /design open home.html`.

## 1. Mason checks each frame by looking at it (board G)

The `design` skill already tells the model to view its frames. Now the host makes sure it happens, as Claude Code's
autoVerify does.

**When a frame was written or changed:**
- Before the run ends, the host gives the model one more step if the model has not viewed that frame since its last
  write.
- The step says: `Look at the frames you changed before you finish: home.html, shop.html. Use view_design, compare
  each with the request and design/DESIGN.md, and fix what does not match.`
- Ask once per frame per request. If Mason inspects the frame and then edits it again, allow one
  follow-up. Ignoring a reminder never triggers another one.

**Recording the result.**
- `view_design` results are recorded per frame: overflow, console errors, blocked requests, and whether a picture
  was seen.
- The model's own verdict comes from a new optional `verdict` parameter on `view_design`: `ok`, or a short list of
  issues. Inspection notes such as “Checking hero spacing” do not count as findings.
- During generation, Flow connects only finished pages. When the run ends, check missing destinations
  against the final set of files, including links recorded in earlier inspections.

**Frame captions on the canvas show the state:**
- `✓ Checked`: viewed after the last write, nothing open.
- `2 issues`: an open overflow, console error or issue from the verdict. Clicking it lists them.
- A live edit shows “Fixing…” or “Updating…” and an active inspection shows “Checking…”.
- “Needs recheck” means a write superseded the last inspection. “Not checked” means the frame has
  never been inspected. Both use muted text.

**Thread.** The Drew card lists each frame with the same state.

## 2. Build it proves the result: compare (board H)

After Build it ends with changes, Mason opens **Compare**: the approved frame and the built page, side by side.

**The built page.**
- It comes from the project's preview (the existing Preview target, or a launch file such as `.mason/launch.json`,
  formerly `.claude/launch.json`).
- Mason shows the command that starts the preview and asks, except at Full access. Then it opens the page the model named. If
  none was named, it opens the page whose path matches the frame's name.

**Compare view.** This is a mode in the Design tab, with a segmented control:
- `Side by side`: the two at the same width.
- `Overlay`: the built page over the frame, with an opacity slider.
- `Difference`: a picture difference, with changed areas tinted.

**What differs.**
- Mason screenshots the built page at the frame's size and compares the two pictures in regions.
- It lists up to 8 differing regions, each as an element and the kind of difference: position, size, colour or
  missing.
- A run's last step gets this list as its check. It is given once, the same rule as §1.

**Buttons.**
- `Fix the differences` sends the list, with both pictures, as a new request.
- `Looks right` closes Compare.

**Words.**
- Header: `Compare · home.html with /index.html`.
- Empty: `Mason could not open the built page. Set it in Preview, then Compare again.`

## 3. Select an element and adjust it (board I)

There is a new tool on the Design tab: `Select` (keyboard S). Click an element, or drag to select several.

**Properties column** (the same column Knobs uses):
- **Text:** font, size, weight, line height, colour.
- **Box:** width, height, padding, margin, gap, radius, border, background, shadow, opacity.
- **Layout:** display, direction, align, justify.

Each value shows the current computed value. When the value comes from a design token, it offers the tokens first,
and a token reads as `--color-accent`.

**Changes apply live and stay pending.**
- A bar above the message box reads `3 adjustments · home.html`, with `Before/After`, `Undo`, `Clear` and
  `Send to Mason`.
- Nothing is written until sent.
- `Send to Mason` sends one request. It lists each element (selector and text) and each property `old → new`, with a
  cropped picture of the element before and after. Mason then makes the change in the source, using tokens where they
  exist.
- If no run is going, `Apply myself` writes simple cases straight to the frame: an inline style, or a token value.
  This counts as a user change, as with Edit text: it is listed in Changes and the model is told about it. `Undo file` and
  `Undo all` take it back; `Undo run` and Rewind leave it (`review-fixes.md`, section 2).

## 4. A design system read from your code, kept item by item (board J)

`Make a design system` gains a first step when the project has code: `Read it from this project`.

**Gathering.**
- Mason reads the project's styles, theme files, components, fonts and logo.
- It uses the `design-system` skill with the project, and the existing `capture` step for a running preview.
- It proposes colours, type, spacing, radius, shadows and a few components.

**Review.**
- A review list in the Design tab shows each proposed item with a sample and `Keep` / `Drop`, like Claude Design's
  approve and reject.
- `Keep all` and `Done` finish the review.
- Only kept items are written to `DESIGN.md` and `tokens.css`.

**Checking against the system.**
- From then on, `view_design` also reports colours and fonts in the frame that are not in the system:
  `Off-system: #ff4d9d (2 elements), font Comic Sans`.
- Frame captions count them as issues (§1).
- `DESIGN.md` follows the open DESIGN.md layout (sections for purpose, colours, type, spacing, components, do and
  don't). Files written by Claude or Stitch therefore read as they are, and Mason's read in theirs.

## 5. Versions of each frame (board K)

**Saving.**
- Every finished write of a frame by a run, and every user change, saves a version: the content, the time, who made
  it (Mason or you), and the request title. Versions live in `.mason/design-versions/`, not in `design/`, so Git
  stays clean.
- The 50 newest versions of each frame are kept.

**History strip.** A focused frame has a `History` button. It opens a strip of small pictures under the frame,
newest first. Clicking one shows it, with:
- `Before/After` against the current version;
- `Restore`, which writes it back as a user change (listed in Changes, and the model is told, as above);
- `Name this version`.

Named versions are never pruned.

**Variants.** `Keep this one` saves the versions it replaced, so nothing a variant did is lost.

## 6. A guided start (board L)

`Start a design` opens a small panel above the message box instead of only filling `Design `.

- **What:** `A page` · `An app screen` · `Slides` · `A logo or icon` · `Something else`.
- **Look:** `Sketch` (rough wireframe, greys) · `Finished`.
- **Design system:** the systems in the project, or `None yet`. If there are none: `Make one first`.
- **References:** `Attach pictures` (images, PDFs) · `Capture a page…`, which runs `browse_page` with `capture` on a
  URL and saves it to `design/assets/`. A picture from outside the project is copied there too, under a name that is still
  free; one in the project is used where it is.
- **Describe it:** the message box, with placeholder `What should it be for, and who will use it?`

Send passes the choices as part of the request. The skill already asks its questions (2.30.0); it skips the ones the
panel answered.

The CLI's `/design new` asks the same choices as a short numbered prompt.

## 7. Draw on a frame (board M)

There is a new tool: `Draw` (keyboard D). It gives a pen in the accent colour, an arrow, a box and an eraser.

- Drawings sit over the frame and are not part of it.
- On Send, the drawing goes with the message as a picture of the frame with the marks, and the chip reads
  `Drawing · home.html ×`.
- The next request also gets the marks' positions: `circle around .hero h1`, or `arrow from .cta to .footer`, so
  models without vision still get them.
- Drawings clear when the answering run ends, as comment pins do.

## 8. Linked screens and Play (board N)

**Linking.**
- Pages opens by default. HTML previews use their document height at the declared width. Pan the canvas to see
  longer pages. Focus and Play keep the device viewport, and slides and SVGs keep their original dimensions.
- Click a page's link count to open Flow with that page on the left. The Flow toggle starts at the start page
  when possible. Each distinct destination appears once on the right, with a labeled curve in the gap.
  Desktop and Phone filter the visible frames. Missing destinations remain visible as warnings.
- A user can link without code: select an element with Select, then choose `Link to…` and a frame. This writes the
  `href` as a user change.

**Play.**
- `Play` in the tab row opens the start frame (`home.html`, or the first frame) full size in the Design tab.
- Links navigate between frames. Back and `Esc` leave.
- A dot strip shows where you are.

**Model side.** The `design` skill says to link screens with real links so the flow can be played. `view_design`
lists links that point to a missing frame: `Link to checkout.html: no such frame`.

## Words (exact)

Live:
- `Drawing home.html · 212 lines`
- `Drew home.html`
- `See it live: /design open home.html`

Check:
- `✓ Checked`
- `2 issues`
- `Not checked`
- `Look at the frames you changed before you finish: …` (§1)

Compare:
- `Compare · home.html with /index.html`
- `Side by side` · `Overlay` · `Difference`
- `Fix the differences` · `Looks right`
- `Mason could not open the built page. Set it in Preview, then Compare again.`

Select:
- `Select`
- `3 adjustments · home.html`
- `Before/After` · `Undo` · `Clear` · `Send to Mason` · `Apply myself`
- `Link to…`

System:
- `Read it from this project`
- `Keep` · `Drop` · `Keep all` · `Done`
- `Off-system: …`

History:
- `History`
- `Restore`
- `Name this version`
- `Before/After`

Start:
- `What` · `Look` · `Design system` · `References` · `Describe it`
- `A page` · `An app screen` · `Slides` · `A logo or icon` · `Something else`
- `Sketch` · `Finished`
- `None yet` · `Make one first`
- `Attach pictures` · `Capture a page…`

Draw:
- `Draw`
- `Drawing · home.html ×`

Play:
- `Play`
- `Link to checkout.html: no such frame`

## Checks

Each platform tests:
- Live: the tab opens on the first streamed bytes in a project with no `design/`; partial redraw; the once-per-request
  rule; the thumbnail row.
- Check: the host's extra step and its once rule; the verdict is recorded; the caption states.
- Compare: the region difference on two known pictures; the list words; the empty state.
- Select: a pending adjustment, before/after, and the Send text with old → new; Apply myself as a user change.
- System: keep/drop writes only the kept items; off-system detection.
- Versions: saved on write, pruned to 50 except named ones, Restore as a user change.
- Start: the panel's choices end up in the request; the CLI prompt.
- Draw: the marks described by element.
- Pages and Flow: full-height previews, direct destinations, a missing-link report and Play navigation.
