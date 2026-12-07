# Models page

Approved 2026-12-06 ("Build as drawn"): boards M1–M5 on the Models page of
https://claude.ai/artifact/3argEqcpbKcoWPu4ytKCHS. Windows, macOS, Linux and every `mason` CLI in the same pass. Sizes
follow `thread-first.md`; check wording rules follow `run-screen.md`; update/llama.cpp/readiness behaviour follows
`updates-models.md` (this page only draws it). Words on the boards are exact unless they are data (model names, sizes,
speeds, counts), which come from the PC, Hugging Face and Mason's records. Nothing is invented: a value Mason doesn't
know is left out, never estimated without saying "about".

## Frame

Opened from the sidebar `Models` row, in the centre. Header: `Models` (20 px semibold), then tabs (36 px, 2 px accent
underline on the selected one): **In use · Picks for this PC · Library `<n>` · Discover · Engines** (6 px accent dot
when a llama.cpp update is available). At the right, while a download runs, a 28 px chip with a 44×4 bar and
`Downloading <name> · <n>%`; clicking it opens Discover's downloads strip. Content padding 24×32.

Mapping from today: My models → In use + Library; Discover → Discover; Downloads → Discover's strip + header chip;
Runtimes + Connections → Engines; Picks for this PC is new. Every function of today's page stays reachable (locations
overlay → Library's `Add a folder or drive…`/places, role filters → Library job filter, adapters/drafts/projectors →
Library rows and the detail panel, context ladder → In use's context select and the detail panel's fit rows).

## M1 · In use

1. **Loaded model card** (white, 12 px radius), two columns:
   - Left: state line (11 px caps, green dot) `WRITES CODE · READY · ANSWERED IN <t> S`, or the loading/failed state from
     `updates-models.md` D; name 24 px; `<quant> · <publisher>` mono; tags (architecture, `<total>, <active> active` for
     MoE, size, `<n> max context`); graphics-memory bar in segments (weights, context, other apps, free) and the line
     `<used> of <total> GB graphics memory · weights · context · other apps` with `<n> GB to spare` (or `Spills <n> GB to
     memory` in amber); three selects with a hint under each: Context window, On the graphics card (layers), Thinking
     (`Off` / `On for planning only` / `On`) — hint `Best for this PC` in green when the value is Mason's recommendation;
     buttons `Reload with changes` (accent, disabled until a select changed), `Test speed`, `Unload`; at the right
     `Last run <n> tok/s · first token <t> s` from the latest run.
   - Right: `WHAT IT CAN DO` table, three columns: ability · declared (from the GGUF/server) · proven (from
     `model-records.json`). Rows: Calls tools, Finishes coding requests, Long context, Thinking, Looks at pages. Proven
     values: `proven · <n> runs`, `<a> of <b>`, `proven to <n>k`, `not yet used`; Looks at pages without a projector
     shows `no picture reader` and `Pick a helper` (opens the Looks at pages job). Footnote exactly:
     `Declared comes from the model file and server. Proven comes from Mason's record of your own runs on this PC.`
   - No model loaded: the card shows the 88 px choose-model pose, `No model is loaded`, and the best pick from M2 with
     its button.
2. **Jobs** list (46 px rows): Writes code, Looks at pages, Searches code, Drafts ahead — model, its state (`● Ready`,
   `◐ Downloading · <n>%`, `○ Optional`, `loads when a check needs it`), `Change` (opens a picker of fitting library
   models for that job). Drafts ahead suggests a small same-family draft model only when one is known to match
   (same tokenizer), with its size; otherwise `None`.
3. **This PC** strip, four cards: Graphics card (`RUNS MODELS` when it's the one used), Memory, Processor, llama.cpp
   (build · backend; the update line and `Update` when B applies).

## M2 · Picks for this PC

- **This PC** card: device, memory, backend; bar of graphics memory models can use, with the loaded model and the
  balanced pick marked.
- **Three picks**: QUICK, BALANCED · RECOMMENDED (accent border, the one accent button), MOST CAREFUL. Each: one-line
  purpose, name, `<publisher> · <quant> · <size>`, fit bar (green fits / amber just fits), fit sentence, a checklist
  (`Declares tool calls · thinking`, picture reader, and the user's own record for that family when there is one),
  button `Download and use · <size>`, `Download · <size>`, or `On this PC · Use`. Picks are read live, never from a hand-kept model
  list: Mason asks Hugging Face for the GGUF repositories of the publishers `ggml-org`, `unsloth`, `bartowski`, `Qwen`,
  `lmstudio-community` (`/api/models?author=<p>&filter=gguf&sort=downloads&direction=-1&limit=20`), takes the 30 with
  the most downloads updated in the last 12 months, keeps those whose chat template declares tool calls, sizes each to
  this PC (largest quant that fits with 16k context, never below `Q3_K_M`/`IQ3_M` — a model that only fits at IQ1/IQ2/Q2
  is left out; prediction heads such as `mtp-*` files are not models), then QUICK = smallest that fits, MOST CAREFUL = largest that fits,
  BALANCED = the most-downloaded fitting one in between (the user's own record for a family moves it up). Cached 24 h.
  Footnote exactly: `Picks are models that declare tool calls, from publishers whose conversions are widely
  used. Sizes include a 16k context. Your own results below count for more than any list.`
- **How your models do on Mason's coding test**: every coding-capable model on the PC, columns Finished, Tool calls,
  Tests, Speed, action. Untested rows: `not tested` + `Test · ~<n> min`. Models that can't code: `not for coding`, no
  button. The test is new: a small fixed project in `shared/model-test/` (the chores page and its 4 browser scenarios; see
  its README) that Mason copies to a temp folder and runs with the normal agent loop in Auto, then records finished
  (yes/no and time), tool calls right/wrong/fixed, scenarios passing, tok/s into `model-records.json` at
  `models[<key>].jobs.test` (beside `jobs.coding`). Same fixture and scoring on every platform; CLI `/models test [name]`.
- **Searches code** card: the code-search model, size, `<a> of <b> passages indexed in <project>`, `See code-search
  models` (Discover filtered to Searches code).

## M3 · Library

- Line: `<n> models on this PC` · `<size> · found in <n> places · checked <when>, <what changed>`; `Look again`,
  `Add a folder or drive…`.
- Places as 30 px chips: name, count · size · path, and `used where they are, never copied` / `the only ones Mason can
  delete`.
- Job filter (segmented, with counts): All, Writes code, Looks at pages, Searches code, Not for Mason; a filter field.
- Table, 54 px rows: model (name + quant mono, second line publisher · architecture · shape, or the needs-newer-llama.cpp
  line in amber), Job, Fits (`● On graphics card` / `◐ Graphics + memory` / `● Too large`), Your runs (`<a> of <b>
  finished`, red when under half, or `not used yet`), Size, action (`Loaded` / `In use` / `Load` / `Use for pages` /
  `Update and load` / `Why?`). Companion files (projectors, drafts, adapters) are shown under their model in the detail
  panel, not as rows.
- **Detail panel** (360 px) for the selected row: name, a plain sentence from the record, `FIT ON THIS PC` rows at 8k,
  32k, 128k (or the model's max), `WHAT IT CAN DO` (declared + your runs), `FILES` (mono, with sizes), actions (one
  accent), `⋯` (Show in folder, Copy path, Delete — Mason downloads only, Remove from library).

## M4 · Discover

- Search field (36 px) + job filter (Writes code, Looks at pages, Searches code, Any) + `Try` chips; right note
  `Only GGUF releases that fit in <ram> of memory`.
- Results list (440 px): name, publisher, downloads, date, and job facts (`tool calls`, `reads pictures`, `thinking`,
  `tool calls not declared` muted, `needs llama.cpp b<n>` amber, `<n> on this PC` green).
- Repository panel: name, publisher, `Open on Hugging Face ↗`; a plain summary (shape, what it's good for, Mason's
  record for files of this repo already on the PC); picture-reader checkbox with size; files table (File, Size, On this
  PC, action): fit sentence with context and expected speed (`about <n> tok/s` only when Mason has a measured rate for a
  similar size on this PC), `BEST FIT` pill on one row (largest that fits all on the graphics card at 16k), `✓ On this
  PC`, `Download · <size incl. projector>` (accent on the best fit only), `Too large for this PC`.
- **Downloads strip** at the bottom of the panel (always visible while any download exists): name, bar, `<a> of <b> GB ·
  <speed> · <time> left`, `Pause`, `Cancel`; finished ones show `Ready · Use` for 1 minute, then move to the Library.

## M5 · Engines

- **Engines** card: llama.cpp row (build, backend, `managed by Mason` / `your own at <folder>`, what it can't load in
  the user's library), update column (B), `Choose my own…`, `Update llama.cpp`; a sub-row `Build for this PC: <backend>
  (<gpu>)` · other choices · `Keeps b<old> until b<new> has answered a test reply`. Transformers and Quantized rows with
  state and their existing actions (`Check again`, `Set up · <size>`).
- **Connections** card: discovered and added servers (loopback only, as today): name, address · model(s), `● Answered
  in <t> s` / `○ Not running`, action (`Use for code`, `Show models`). `Add a server…`.
- **Runtime output**: one dashed row with `Open log` (today's bounded model log).

## CLI

`/models` shows the same In use summary (model, state, memory line, what it can do, jobs); `/models picks`,
`/models library [job]`, `/models search <text>`, `/models test [name]`, `/models runtime` (as today) and
`/models connections` print the matching tables with the same words.
