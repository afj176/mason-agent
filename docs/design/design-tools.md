# Design in Mason

Status: approved 2026-12-11 with mockup boards A–E (redrawn in Mason's own window the same day). Part 2 and 3 of `svg-design-computer-use.md`.
Ships on Windows, macOS, Linux and each platform's `mason` in the same change. No code from Open Design or doop.

## 1. What we copy, and from whom

**Claude Design** (Anthropic Labs, 2026-04): you describe a design in chat and Claude builds it on a canvas beside the
chat. You refine it by chatting, by commenting on one element, by editing text in place, and with knobs for spacing,
colour and layout that Claude makes for the design. A design system is made once from your codebase and design files
and used by every project after. It makes prototypes, wireframes, explorations, decks and marketing pages, can grab
parts of a live website, exports PDF, PPTX, standalone HTML or Canva, and hands a bundle to Claude Code.
Sources: Anthropic's launch post (2026-04-17) and Appwrite's write-up.

**Codex** has no design canvas of its own. It reads and writes Figma through Figma's MCP server, generates mockup
images, and builds the screen as code in the same conversation.

**Open Design / doop** (research, `svg-design-computer-use.md` §3): designs are HTML files, a `DESIGN.md` and
`tokens.css` describe the design system, the agent writes frames in chunks and they update live, the agent looks at
a screenshot of its own frame, and comments on elements come back as one revision.

**Mason's shape.** Mason is already where the code lives, so there is no hand-off step: a design is files in the
project, made by the same agent and the same model that then builds it. We copy Claude Design's loop (chat beside a
live canvas, comment on an element, edit text in place, knobs, design system, variants, exports) and keep Mason's own
rules: one tool per job, files in the project, every platform and the CLI, any model.

## 2. Designs are files

```
design/
  DESIGN.md            the design system: purpose, voice, colours, type, spacing, components (Open Design's format)
  tokens.css           the same as CSS variables (--color-*, --font-*, --space-*, --radius-*)
  home.html            a frame: one self-contained page or screen
  home.v2.html         a variant
  pitch/01-title.html  a deck: one frame per slide, in a folder, ordered by name
  icons/logo.svg       SVG frames
```

- A frame is an `.html` or `.svg` file under `design/`. Its size comes from `<meta name="mason:frame" content="1440x900">`
  (or the SVG's `viewBox`); presets: Desktop 1440×900, Tablet 834×1194, Phone 390×844, Slide 1920×1080.
- Frames link `tokens.css` and may use only local files: no network fetches (fonts and pictures are copied into
  `design/assets/`). Preview, the Design tab and pages in replies reach nothing but this computer, so what a page takes
  from the web is missing there.
- Knobs (§4.3) are CSS variables a frame declares with `/* knob: label, min–max */` beside them.
- Git tracks it all; Undo, review and the Changes panel work on design files like any others.
- Open Design projects (`DESIGN.md`, `tokens.css`, `open-design.json`) and doop exports (`designs/*.html`, token CSS)
  open as they are; Mason reads their files and never rewrites their own metadata.

## 3. Tools the model gets

One tool per job (rule from `harness-like-codex-claude.md`): writing frames uses `write_file` and `edit_file`;
reading the design system uses `read_file`. Only what those can't do gets a tool:

| Tool | Does |
| --- | --- |
| `view_design {path, size?, region?}` | Renders a frame in the sandboxed view and returns a PNG (to models that read images) or the visual role's description (to models that don't), plus console errors and any element that overflows the frame. |
| `browse_page` step `capture {selector}` | On a site the user allowed: returns that element's HTML with its computed styles inlined and its pictures saved under `design/assets/`, so a frame can match a live product (Claude's web capture). |

- `view_design` is offered when the project has a `design/` folder or the request mentions design; it joins the
  **Design** tool group otherwise (enable_tools).
- Built-in skill `design` (same mechanism as `winui-project`): added when the request is design work or touches
  `design/`. It holds the frame rules above, "look at every frame you write with view_design before you finish",
  "use the tokens, never raw colours", and how to declare knobs. Small models get the rules without a bigger prompt
  for everyone else.
- Built-in skill `design-system`: used by **Make a design system** (§4.4).

## 4. In the app

### 4.0 Part of Mason, not a separate tool

Design uses Mason's own window, theme and parts, on every theme family and in light and dark: the title bar and model
pill, the sidebar (collapsed to its icon rail while the side panel is open), the session header, the "Worked …" step
pill, the bear result cards, the message box with its mode pill, and the side panel's tabs, buttons and hint row. No
new colours, fonts or window chrome; a frame's own colours appear only inside the frame.

### 4.1 The Design tab (board A)

The side panel (Changes · Preview · Files) gains a fourth tab, **Design** with a frame count, when the project has a
`design/` folder or a run writes one. Its tab row carries **Export** and **Build it** (primary) beside the close
button, like Changes carries Undo these / Keep these; its second row has All frames · Desktop · Phone and the tools;
its hint row says what a click does. It shows the frames as a canvas: frames laid out in a grid at a readable scale, named under each, a deck shown as
a row of slides. Zoom (Ctrl+wheel, Fit, 100%), pan, and click a frame to focus it.

- **Live while the model writes.** When the agent writes or edits a frame, that frame redraws as the file changes
  (patched in place, scroll kept), with a thin accent outline and "Mason is drawing" under it until the step ends.
  A model writing a long frame in one `write_file` call shows it filling in as the call streams.
- **In the thread:** a run that drew frames ends with a bear card, "Drew 2 frames", listing each frame and its size
  with **Open in Design** (board B), the way a run that changed files ends with Ready to review. Make a design system
  ends with a card showing its colours, type and components (board C). Build it ends with the usual Ready to review
  (board D).
- **Inline in the thread:** a reply containing an ```svg block draws it as it streams (still image, no scripts); an
  ```html block gets **Open in Design**.
- Every frame renders in a sandboxed web view: scripts allowed for prototypes, no network, no file access outside
  `design/`, a fresh origin per frame.
- Toolbar: frame size preset · **Comment** · **Edit text** · **Knobs** · **Variants** · **Export**.

### 4.2 Comment and edit (board B)

- **Comment:** click an element in a frame, type a note. Notes stack as pins on the frame and as chips above the
  message box ("2 comments on home.html"). **Send** turns them into one request that names each element by selector,
  text and position. Same pattern as comments on diff lines.
- **Edit text:** click text in a frame and type. Mason writes the change back to the file by replacing that exact text
  in the source; if it appears more than once, the change becomes a comment instead (`Couldn't tell which "Sign up"
  to change: sent as a comment`).
- No free drag and resize of elements in this change: frames are code, and a dragged element has no single right
  place in the source. A comment ("move this under the title") does the job. (Decision for the user, §8.)

### 4.3 Knobs (board B)

**Knobs** shows a slider or colour well for each variable the frame declares as a knob, and for the main tokens in
`tokens.css`. Moving one changes the frame live; **Keep** writes the value into the file, **Reset** puts it back. The
model can be asked "add knobs for spacing and accent" and declares them, as Claude makes its sliders.

### 4.4 Design system (board C)

- **Make a design system** (Design tab menu, or `/design system`): Mason runs a request with the `design-system`
  skill. The model reads the project's styles, components and any pictures or documents the user attaches, and
  writes `design/DESIGN.md` and `design/tokens.css`. Shown as a card: colours, type scale, spacing, radius, a few
  components, each from the tokens.
- Every design request afterwards reads them (the `design` skill says so). Several systems can live side by side as
  `design/<name>/DESIGN.md`; the Design tab picks one.
- A design system from Open Design or doop is used as it is.

### 4.5 Variants (board C)

**Variants** on a focused frame asks "How many?" (2–4) and an optional direction. Each variant is a helper on the
same model (rule: helpers-background-design), writing `name.v2.html`, `name.v3.html`… side by side in the canvas as
they draw. When they need your OK, their questions come one at a time. **Keep this one** renames the chosen variant over the original and moves the rest to `design/old/`.

### 4.6 Export (board D)

Per frame, per deck, or all: **PNG** (1× and 2×), **PDF** (decks one slide per page), **SVG** (SVG frames as they
are), **Standalone HTML** (one file, assets inlined). An export never writes over a file: the next one is `home 2.png`. PPTX and Canva are not in this change (§8). **Build it** is the
hand-off: a request "Build design/home.html into the app using the project's own components", which is what Claude
Code's handoff bundle does, without a bundle.

### 4.7 How the parts know about each other

Boards A–E are one feature, not five screens. Build it on one core model per platform (Windows `Mason.Code.Core`,
macOS `MasonCore`, Linux `core`), shared by the app and `mason`, and make every surface a view of it:

- **One design state per project and session:** the frames in `design/` (path, size, kind, deck order), the design
  system in use, open comments (frame, element, note), knob values not yet kept, running variants and their helpers,
  and which frame is focused. The thread card, the Design tab, the message box chips and the CLI all read this state;
  none keeps its own copy.
- **Files are the truth.** A write by the model, a text edit, Keep on a knob, Keep this one on a variant, or a change
  made outside Mason all arrive the same way, as a change to a file under `design/`. The state reloads from it and
  every view updates: the tab redraws that frame, the thread's "Drew N frames" card updates its list, `/design`
  lists the new size.
- **Thread ↔ tab:** a run that writes a frame opens the Design tab if it is closed (as Changes opens for edits) and
  focuses that frame; Open in Design on a card focuses the same frame; clicking a frame name in a step or card does the
  same. The tab's frame count matches the card.
- **Comments ↔ message box:** a pin added in the tab appears as the chip above the message box at once; removing the
  chip removes the pins; Send turns them into one request in this session, and the run that follows shows its edits
  live in the tab. Pins clear when that run ends.
- **Knobs ↔ design system:** knobs show the tokens from the design system in use plus the frame's own; Keep on a token
  writes `tokens.css`, so every frame that uses it redraws, and the design system card shows the new value.
- **Variants ↔ helpers:** each variant is a helper run listed in the thread's steps like any helper, drawing into the
  canvas; Keep this one is a file change, so Changes and Undo cover it.
- **Build it ↔ Changes and Preview:** Build it sends one request in this session; its edits go to Changes and Ready to
  review as usual, and when it is done the Preview tab opens on the built page beside the frame it came from.
- **Export:** one exporter used by the tab's Export menu, the card and `/design export`, so the files are the same.
- **CLI ↔ app:** `/design open` hands the same session to Mason Agent; anything done in the app (comments, knob keeps,
  Build it) is part of that session, and the terminal shows it when it continues.
- **Rewind, Undo and sessions:** design files are ordinary files, so Esc Esc rewind, Undo all and Keep all cover them,
  and switching sessions switches the design state with it. What you change in the tab yourself is yours: Undo run and
  Rewind leave it (`review-fixes.md`, §2).

## 5. In `mason` (board E)

- Frames are written the same way; `mason` prints `Drew design/home.html · 1440×900 · open: .mason/out/home.png` with
  the rendered picture saved, since a terminal can't show it.
- `/design` lists frames; `/design open NAME` brings this session up in Mason Agent on the Design tab with that frame
  focused (board E). `mason` ships with the app, so the app is always there. Comments, knobs and Build it made in the
  app reach the terminal session as one request.
- `/design system` makes a design system; `/design variants NAME 3`; `/design export NAME png|pdf|svg|html`.
- Comments from the terminal are plain requests ("on home.html, make the hero shorter").

## 6. Rendering, per platform

Sandboxed web view everywhere (WebView2, WKWebView, WebKitGTK 6), since frames are HTML and prototypes run scripts.
Inline still SVG in the thread draws natively (Direct2D SVG, a Swift SVG view, librsvg). The CLI renders with the same
headless browser Mason already uses for `browse_page`. Linux builds without WebKitGTK show frames as rendered PNGs
(refreshed after each write) and say so.

## 7. Checks

- A frame written in chunks updates the canvas before the write ends; an edit patches without losing scroll.
- `view_design` returns a PNG at the frame size; overflow and console errors are reported; a frame fetching the network
  is blocked and reported.
- Comment → one request naming each element; text edit writes back exactly once or falls back to a comment.
- Knob moves are live; Keep writes the value; Reset restores.
- Design system request writes both files; later design requests include them; Open Design and doop files open as is.
- Variants run as helpers and land side by side; Keep this one renames and moves the rest.
- Exports: PNG sizes, PDF page per slide, standalone HTML has no external references.
- CLI: `/design` commands, rendered PNG paths.
- Parity: the same checks on Windows (CodeChecks), macOS (`swift test`), Linux (meson tests in Docker), plus app
  captures of boards A–E.

## 8. Decisions (approved 2026-12-11)

1. **No drag and resize** of elements on the canvas in this change; comments and text edits instead (§4.2).
2. **No PPTX or Canva export**; PDF covers decks (§4.6).
3. **Design is a tab in the side panel**, not a separate page as Claude Design is, because Mason's designs live in the
   project beside the code.

## 9. Build contract

Exact shapes and words for the three builders. Anything the user or the model reads is copied word for word.

### 9.1 Design state (core library, one per platform)

`DesignState` lives in the core library (Windows `Mason.Code.Core`, macOS `MasonCore`, Linux `core`) and is used by
the app and `mason` alike. It is rebuilt from files; nothing in it is a second source of truth.

- `frames`: every `.html` and `.svg` under `design/` except `design/old/`, `design/assets/` and `design/ds*/`, sorted
  by path. Each: `path` (relative to the project), `width`, `height`, `kind` (`page`, `slide`, `svg`), `deck` (the
  folder for slides, else none), `variantOf` (for `name.vN.html`). Size: `<meta name="mason:frame" content="WxH">`,
  else the SVG `viewBox`/`width`/`height`, else a slide in a deck folder is 1920×1080, else 1440×900.
- `system`: the design system in use: `design/DESIGN.md` + `design/tokens.css`, or `design/<name>/…` picked in the
  tab (saved per project); its display name is DESIGN.md's first `# ` heading without "design system" repeated, else
  the folder name. Open Design and doop files are read as they are.
- `tokens`: CSS custom properties in `tokens.css`, each `{name, value, kind: color|length|number|other}`.
- `knobs(frame)`: the frame's own `--name: value; /* knob: Label, min–max */` declarations plus colour and length
  tokens; each `{label, variable, value, kind, min, max, source: frame|tokens}`.
- `comments`: `{id, frame, selector, text (first 80 chars of the element's text), description, x, y, note}`.
  Saved in the session (like review comments) so they ride with the session, rewind and the hand-off.
- `focus`: the focused frame or none; `drawing`: frames being written right now (with the partial text if the
  platform streams it); `variants`: running variant helpers `{frame, file, helperId, state}`.
- Watching: the core watches `design/` (FileSystemWatcher / FSEvents / GFileMonitor), debounced to 80 ms, and raises
  one `designChanged(paths)` event. Model writes raise it directly as well, so a write shows even before the watcher
  fires. Every view (tab, cards, chips, CLI) listens to this one event.

### 9.2 Model tools and skills

- `view_design` (Design tool group, also offered whenever the project has `design/` or `Facts` says the request is
  about design):
  - description: "Render a design frame from design/ in a sandboxed browser and look at it: returns a picture (if you
    read images) or a description, plus console errors and anything that overflows the frame. Use it on every frame
    you write before you finish."
  - parameters: `path` (string, required: a frame under design/), `size` (string, optional: `WxH`, default the frame's
    size), `region` (string, optional: a CSS selector to crop to).
  - result text: `"{path} · {W}×{H}"` then `"Console: none"` or the console lines, then `"Overflow: none"` or one line
    per element (`"{selector} is {N}px wider than the frame"`); frames that fetch the network get
    `"Blocked: {url} (frames load only local files)"`.
- `browse_page` gains the step `{"action":"capture","selector":"…"}`: returns the element's HTML with computed styles
  inlined; pictures it uses are saved under `design/assets/` and the HTML points at them. Result line:
  `"Captured {selector}: {N} elements, {M} pictures saved to design/assets/"`.
- Fix while here: `browse_page` is offered wherever a browser is installed on every platform (it is still gated on
  "about a page" on macOS; Linux was fixed in #140).
- Built-in skill `design` (added when `design/` exists and the request or touched files concern design, or the
  request asks to design/mock up/prototype/draw a page, screen, slide, deck, logo or icon). Text:

  > Design work in this project lives in design/. A frame is one self-contained .html or .svg file; set its size with
  > <meta name="mason:frame" content="1440x900"> (Desktop 1440x900, Tablet 834x1194, Phone 390x844, Slide 1920x1080).
  > A deck is a folder of slides ordered by file name. Link design/tokens.css and use its variables, never raw
  > colours or sizes, so the design system stays the one source. Read design/DESIGN.md first when it exists. Frames
  > load only local files: copy fonts and pictures into design/assets/. Declare a knob by putting
  > /* knob: Label, min–max */ after a CSS variable. Look at every frame you write with view_design before you
  > finish, and fix what it reports.

- Built-in skill `design-system` (added for Make a design system):

  > Make the project's design system from what it already uses. Read its stylesheets, theme files and main components
  > (buttons, cards, inputs, navigation) and any pictures or documents attached. Write design/DESIGN.md (purpose,
  > voice, colours with names and uses, type scale, spacing, radius, components with their states) and
  > design/tokens.css (the same as CSS variables: --color-*, --font-*, --text-*, --space-*, --radius-*). Use the
  > values the code really uses; name what you inferred as inferred.

### 9.3 On-screen words

Panel and canvas (boards A–D):
- Tab: `Design` then the frame count (e.g. `Design 2`). Tab row actions: `Export ⌄`, `Build it` (primary).
- Second row: segmented `All frames` · `Desktop` · `Phone`; tools `Comment` · `Edit text` · `Knobs` · `Variants`;
  zoom percent. Focused: `‹ All frames` then the frame name.
- Under a frame: `{name} · {W}×{H}`; while written: `{name} · drawing` (accent).
- Hint rows: canvas `Frames in design/ · redraws as Mason writes · Ctrl+wheel to zoom · F to fit` (macOS: `⌘+scroll`);
  focused `Click an element to comment · Edit text: click text and type · Knobs change the frame live`; variants
  `Keep this one replaces {frame}; the others move to design/old/`; with Export open
  `Build it asks Mason to build this frame into the app with the project's own components`.
- Empty tab (no frames): `No designs yet` / `Ask Mason to design a page, a screen or a slide deck, and it appears here.`
- Comment popover: `Comment on {description}`, buttons `Cancel`, `Add`. Pins are numbered in the accent colour.
- Message box chip: `{N} comment · {frame} ×` / `{N} comments · {frame} ×` (several frames: `{N} comments on {M}
  frames ×`); placeholder while chips are present: `Add anything else, or send the comments`.
- Edit text: changes write back; the thread gets a note `You changed text in {frame}: "{old}" → "{new}"`. Ambiguous:
  `Couldn't tell which "{text}" to change: sent as a comment` and it becomes a comment chip.
- Knobs column: `Knobs`; buttons `Reset`, `Keep`.
- Variants ask (message-box answer card, like other asks): `How many variants of {frame}?` choices `2`, `3`, `4`, plus
  `Direction (optional)`; header `Variants of {frame}`, right side `{N} helpers · same model`; button
  `Keep this one`.
- Export menu: segmented `This frame` · `All` · `Deck`; rows `PNG` `1× · 2×`, `PDF` `a page per slide`, `SVG`
  `SVG frames only` (disabled for HTML), `Standalone HTML` `one file`. After saving: `Saved {file} to Downloads` with
  `Show in folder` (macOS: `Show in Finder`).
- Build it sends: `Build design/{frame} into the app using the project's own components.` When that run ends with
  changes, Preview opens on the built page.

Thread cards (same component as Ready to review):
- Frames drawn: headline `Drew {N} frames` / `Drew 1 frame`, line `design/ · {system name} design system` (or
  `design/` with no system), rows `{name}` + `{W}×{H}`, action `Open in Design` (primary). Shown when a run wrote
  frames; if it also changed other files, Ready to review shows as well, below it.
- Design system made: headline `Made the {name} design system`, line `design/DESIGN.md · design/tokens.css`, body
  swatches (up to 5 colours with names), type line (`Display` · `Heading` · `Body` + family), up to 3 component
  samples, action `Open`.

CLI (board E):
- After a run that wrote frames, per frame: `Drew {path} · {W}×{H} · picture: .mason/out/{name}.png`.
- `/design` lists `design/ · {system} design system` then frames with sizes (`{N} slides · 1920×1080` for decks).
- `/design open NAME` → `Opened {name} in Mason Agent · this session, Design tab`.
- `/design system`, `/design variants NAME N`, `/design export NAME png|pdf|svg|html` →
  `Saved .mason/out/{file}` (`· {N} pages` for PDF).
- Help row: `/design · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html`.

### 9.4 Hand-off from `mason` to the app

`/design open NAME` saves the session, exports it with the existing session transfer (Windows
`CodeSessionTransfer.Export`, macOS `SessionTransfer`, Linux the same), and starts or activates Mason Agent with
`--open-session <file> --design <frame>`:
- Windows: launch `MasonAgent.exe` with the arguments; a running instance gets them through `AppInstance` redirection
  and reads them in `Activated` (today it only focuses).
- macOS: `open -b <bundle id> --args …`, read in the app delegate (and a running app via
  `NSWorkspace.OpenConfiguration` arguments or an `NSDistributedNotificationCenter` post).
- Linux: `Gtk::Application` with `HANDLES_COMMAND_LINE`; a second `mason-agent --open-session …` reaches the running
  app.

The app imports the session (an id it already has is opened, not duplicated), selects it, opens the Design tab and
focuses the frame. From there the session continues in the app; design comments are session state, so they travel
with it.

### 9.5 Parity and checks

Every item above lands on Windows, macOS and Linux in this change, with checks in each platform's suite: state from
files (sizes, decks, variants, systems, tokens, knobs), watcher → one event, `view_design` result text and network
block, capture step, both skills' tests and texts, cards built from a run, comment → request text, text edit write-back
and ambiguity fallback, knob Keep writes `tokens.css`, variants Keep moves the rest, exports (PNG size, PDF pages,
standalone HTML has no external references), CLI `/design` outputs, hand-off arguments parsed.
