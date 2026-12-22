# Mason Design, round 3: an aligned canvas

Status: approved 2026-12-21 from the prototype (https://claude.ai/artifact/PkHyKNFg8vCs6RiMNwpR1S). The prototype is the
spec for look and movement; this file is the spec for rules and words. It builds on `design-tools.md` and
`design-live.md`, and replaces two parts of the latter's §8: the `All · Desktop · Phone` filter, and pages shown at their
full height in Pages.

Parity: Windows, macOS and Linux in one change per part.

| Part | What | Sections |
| --- | --- | --- |
| 1 | Groups, By size and By page, equal cards, reserved places, draw what is missing | §1–§5 |
| 2 | Look (the whole design system, live) and Match (where the set disagrees) | §6, §7 |
| 3 | Stretch a page, and still pictures on the canvas for speed | §8, §9 |

## Why

Frames were laid out in one grid in file order, each at its full page height. One tall phone page made its whole row
tall and left holes beside every other card. Nothing said which frames belonged together, or which were missing.

## 1. Groups

Every frame belongs to one group. The first rule that fits decides; file names never choose the group.

1. **Declared.** `<meta name="mason:kind" content="Poster">` names the group, whatever the word is (trimmed, at most 24
   characters). `Desktop`, `Tablet` and `Phone` in any case mean the size groups below.
2. **Slides.** A frame in a deck folder that is not taller than it is wide: `Slides · Pitch`, from the folder's name.
3. **Graphics.** An SVG frame.
4. **Size**, from the declared width and height:
   - `Phone`: 300–480 wide and taller than wide.
   - `Tablet`: 481–1024 wide and at least a fifth taller than wide, or 1000–1199 wide, at least 700 high and at least a
     fifth wider than tall.
   - `Desktop`: 1200–1920 wide and at least 700 high.
5. **Its own size** otherwise: `1080 × 1620`.

Order: Desktop, Tablet, Phone, decks by folder, declared and own-size groups by name, Graphics. Variants (`home.v2.html`)
stay out of the overview, as today.

**Page.** Frames in Desktop, Tablet and Phone are *pages*. Two frames are the same page at two sizes when their paths match
after removing one size word (`mobile`, `phone`, `tablet`, `desktop`), either as a folder or at the start or end of the file name
beside `-`, `_` or `.`: `home.html` with `mobile-home.html`, `phone/home.html` or `home.tablet.html`. A second frame with the
same page and size keeps its full name as its own page.

**Title.** The file name without its extension, without the size word (pages only) and without leading digits (slides
only), separators as spaces, first letter capital: `how-it-works.html` is `How it works`. A name with nothing left keeps the
original. The tooltip has the path and size.

**Order in a group.** Pages: the start page first, then by page key. Everything else: by path.

## 2. Views

The toolbar has `By size` · `By page` · `Flow`, replacing `Pages` · `Flow` and `All` · `Desktop` · `Phone`. By size opens first.
Flow is unchanged.

**By size.** A heading for each group, with its count: `Desktop  9 pages`, `Slides · Pitch  3 slides`, `Poster  1 piece`.
Cards in a row have one height. Small groups share a row.

**By page.** One set for each page, headed by its title: its Desktop, Tablet and Phone cards side by side at one height. Every
set has the same slots, so sets line up down the canvas. An empty slot is dashed (§5). Groups that are not pages follow
below, as in By size. With only one size in the project the sets have one slot.

**Cards.**
- A card shows the first screen of its page. When more follows, its bottom edge is shaded.
- Resting the pointer on a card for a quarter of a second glides the page to its end and back when the pointer leaves.
- Title above the card, then issues, state or link count, as today. By page has no title on a page's cards, as the set has it; an issue still shows.
- Click opens the frame, as today.

**Card size.** A slider replaces the percentage. Until the user moves it, cards take the largest size at which every
group is visible without scrolling. Ctrl+wheel moves it too. Cards are laid out again at the new size, so rows stay
whole. `F` goes back to automatic. The wheel scrolls up and down. Flow, focus and variants keep the percentage.

**Movement.** Cards glide to their new places when the view, the size or the set changes, where the toolkit can animate
them. Nothing moves with reduced motion on.

## 3. Geometry

The three platforms share the rules, not code. `shared/tests/design-board.json` holds frames, window sizes and the
expected groups, pages, titles, positions and sizes; each platform's tests run every case, within half a pixel. The
reference is `board()` in `windows/src/Mason.Code.Core/CodeDesignCanvas.cs`. Change the rules there, write the file again with
`node windows/tests/browser/design-board.cjs --write`, then follow on the other platforms.

## 4. Reserved places

While a run draws, links from finished frames to frames that do not exist yet get a place at once: a dashed card with
the title, in the group and at the size of the page that links to it. When that frame starts to draw it takes the
place, so nothing jumps.

- A place counts as neither a frame nor a missing link, and cannot be opened.
- When the run ends, places nobody filled go away and the link is reported as missing, as today.
- A frame being drawn keeps its card at the size it will have. The page fills in from the top.

## 5. Draw what is missing

Only when the project has pages at two sizes or more, and a page has not been drawn at one of them:

- By size: after the count, `2 of 9 pages` and a link `Draw the other 7`.
- By page: the empty slot reads `Draw phone`.

Either sends one request in this session, like Build it, and is off while a run is going:

`Draw the phone version of these pages: design/faq.html, design/food.html. Save them as design/mobile-faq.html,
design/mobile-food.html at 390x844. Match design/mobile-home.html.`

One page reads `Draw the phone version of design/faq.html. Save it as …`. New names follow the pattern the project already uses for
that size, else `mobile-`, `tablet-` or `desktop-` before the name. The size and `Match` come from the first page that has that
size.

**What the model is told.** The `design` skill also says: declare `mason:kind` for anything that is not a page, screen or slide;
name another size of a page `mobile-NAME.html`; the Design tab redraws by itself, so never ask the user to refresh it.

**In `mason`.** `/design` lists frames under the same headings, in the same order: `Desktop · 9 pages`, `Phone · 2 of 9 pages`, then
one line for each frame as today. A deck stays one line, and variants come last under `Variants`.

## 6. Look (part 2)

A bar over the bottom of the canvas that changes the design system on every frame at once, without the model. The rules are
`DesignLook` in `windows/src/Mason.Code.Core/CodeDesignLook.cs`; `shared/tests/design-look.json` holds the cases.

**What is offered** comes from `tokens.css` and how the pages use it, never from a token's name alone.

- **Colours:** a well for each family, at most six, in file order. A family is a colour and the ones that extend its name with a
  dash (`--c-primary`, `--c-primary-600`, `--c-primary-100`); when only numbered ones exist (`--teal-700`, `--teal-500`) the one
  nearest 500 leads. Only families whose lead is a real colour count (OKLCH chroma .075 or more). With three or more
  families of several colours, single colours are left alone: they carry a meaning, such as danger.
- **Spacing:** the length tokens used in a padding, margin or gap. **Corners:** in a radius, below 100 px, so pills stay
  pills. **Titles:** in a font size, 20 px or more. A token made from another (`--gap: var(--space-4)`) counts as a use of that one.
- What the project has no tokens for is not offered. When pages set their own radius, Corners reads `Set in the pages`.

**What it does.**

- Changing a family's lead moves the others by the same step in OKLCH: lightness and hue by the difference, strength by the
  ratio. A tint (lightness above .9) moves a tenth as far in lightness, so it stays a tint. A colour the screen cannot show loses
  strength until it can.
- **Shuffle** (Space while the bar is open): a new hue for each family, which keeps its lightness and strength.
- Spacing (.6 to 1.6) and Titles (.75 to 1.25) multiply every length in the token, inside `clamp()` too. Corners (0 to 28 px)
  sets the largest and scales the rest with it. Whole px; other units to three decimals.
- A shuffle or a reset spreads from the middle of the canvas over 0.7 s and eases on each page. Sliders and wells follow the
  hand. With reduced motion on, nothing eases.
- `Hold for before` shows the pages as they were while it is held. `Reset` starts again. Closing the bar without Keep (`Look` again, or Esc) resets.
- `Keep` writes the values to `tokens.css` in one change, as a user change that Undo covers, tells the model, and closes the bar.
  It is off while a run works.
- The bar takes one row when it is 960 px wide, two from 560, else three. The canvas keeps what it shows clear of it.

## 7. Match (part 2)

Mason measures the parts pages share, at each page's own size, when it loads on the canvas. The rules are `DesignMatch` in the
same file and `measureParts()` in the frame script.

- **Title:** the size of the first visible `h1`.
- **Header:** the first `header`, `nav`, banner or navigation at the top of the page, at least six tenths as wide and less than four tenths
  of the first screen high. One with a large title in it is a hero, not a header. **Footer:** the last one as wide. Both with their
  height and visible links.
- **Main button:** the largest filled button or link near the title on the first screen.

Pages are compared within Desktop, Tablet and Phone, never across them, and never while a run works.

- Titles (within 1 px) and link counts: more than half of the pages agree. Heights (4 px, a footer's 24 px): three in four.
  At least two pages agree. A page with links leads one with none.
- One finding for a part: links first, then height.

`2 to match` in the toolbar opens the list, and the pages in it are outlined on the canvas while it is open. With none it reads
`✓ All match`. It shows once every page has been measured.

- `Use 72 px` when a token has that size and every page that would change uses `tokens.css`. With two sizes, both are offered. It
  changes the page's own rule for its `h1`, or else the `h1` itself, as a user change.
- `Ask Mason to match` otherwise: it adds the finding to the message box for the user to send.
- `Leave it` remembers the finding for the project (`.mason/design-match.json`). It comes back when other pages differ or the
  majority's value changes.
- A finding is a suggestion, never an issue: it does not change `✓ Checked`.

## 8. Stretch (part 3)

An open page has a handle at its right edge. Dragging it shows the page at any width from 320 to 1440 and catches at 390, 834 and
1440 (within 14 px). It changes nothing in the file. The arrow keys move it by 20 px, a double click puts it back, and so does
opening another page, a tool or History. Slides, pieces and SVG have no handle.

- The caption under the page says `home.html · 390×900 · runs 116 px off the edge`, or `· fits`. The prototype had this in the
  toolbar; Mason's toolbar holds the page's tools there.
- Scrollbars take no room, so 390 means 390.
- `Desktop · Phone` in the toolbar switches between the sizes of the same page.
- The group's other pages stand in one row under the open page, 64 px high; as many as fit, nearest first. A click opens one, and so
  do the left and right arrow keys. The row is not shown with History, with Look, or in a tab under 420 px high.
- A tab too narrow for one row of tools puts them on a second row.

## 9. Still pictures (part 3): measured, not built

The plan was a picture for each frame, with only a few live pages. Measured first, on 2026-12-22, with 15 to 60 frames:

| Windows | Live pages |
| --- | --- |
| Time to show 20 | 0.2 s |
| Scrolling | 60 frames a second, longest frame 21 ms, also with 60 |
| Memory, 15 frames in the app | one page process for all of them, about 500 MB with the browser itself |

Live pages are as fast as pictures here, and Look, Match and the glide need them. So Windows keeps live pages.

Linux and macOS use one web view for each frame. Linux, WebKitGTK 2.52 drawing in software, 20 pages 1440 x 2400:

| Linux | Page processes | Memory (PSS) | All loaded |
| --- | --- | --- | --- |
| A process for each frame | 20 | 4.3 GB | 0.6 to 1.1 s |
| One process shared by the frames | 1 | 3.1 to 3.2 GB | 0.7 s |

So Linux's design frames share one page process; each keeps its own address, filter and message handlers. A page that crashes
takes the other frames' drawing with it, as on Windows. Only the small pages in the row under an open page are pictures there.
Memory for each frame is still high in software drawing; it has not been measured on a real graphics card. If it is high there
too, pictures for the cards out of sight are the next step. macOS keeps live pages and has not been measured.

## Words (part 1, exact)

- `By size` · `By page` · `Flow`
- `9 pages` · `1 page` · `3 slides` · `1 slide` · `2 pieces` · `1 piece` · `2 of 9 pages`
- `Draw the other 7` · `Draw phone` · `Draw tablet` · `Draw desktop`
- Hint: `Point at a page to scroll it · Click to open it · F to fit`
- Slider's name: `Card size`

## Words (parts 2 and 3, exact)

- `Look` · `Colours` · `Shuffle` · `Spacing` · `Corners` · `Titles` · `Hold for before` · `Reset` · `Keep` · `Set in the pages`
- `Kept the look: 14 values in tokens.css.`
- `2 to match` · `✓ All match` · `Use 72 px` · `Ask Mason to match` · `Leave it`
- `Desktop titles`: `72 px on 5 pages, 54 px on Events, Hours, Rides and Tickets.` · `Phone footer`: `4 links on Home, none on Rides.`
- `Titles use 72 px on 4 more pages.`
- `Give design/mobile-rides.html the same footer as design/mobile-home.html (4 links).`
- `runs 116 px off the edge` · `fits` · the handle's name: `Page width`

## Checks (parts 2 and 3)

- Every case in `shared/tests/design-look.json`, and `windows/tests/browser/design-parts.test.cjs` for the parts.
- Keep keeps the file's line ends and byte order mark, skips comments, and cannot write past a declaration.
- Harbor Play finds two things to match: titles and the phone footer. Its Home runs 116 px off the edge at 390.
- The running app beside the prototype, dark and light, in a wide and a narrow side panel.

## Checks (part 1)

- Every case in `shared/tests/design-board.json`.
- A link to a missing frame is a place during a run and a missing link after it.
- The draw request names the files, the new names, the size and the page to match.
- The running app beside the prototype, dark and light, in a wide and a narrow side panel.
