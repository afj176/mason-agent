# Models page

## Setup and fit update, 11 December 2026

This section supersedes the original boards below where the behavior differs.

- **In use** offers setup before the first coding load. Choose the context window, compute device and supported
  thinking mode. Use recommended restores the suggested size and device. Review a switch before stopping the
  running model. A remembered setup uses the successful context, including a smaller size negotiated at startup.
- **Library** opens setup for a local coding model. Fit at 16K is a comparison point. Check the individual context
  sizes in the details, then use setup for the estimate at the size you intend to run.
- **Picks and Discover** offer a download review. Downloading a recommendation leaves the running model alone.
  The Downloads button remains visible when idle. Open a completed download to configure the model.
- **Engines** links back to a pending setup.

### CLI

Use the model number from `/models list` or a matching name. Bare `/models setup` still offers discovery.
These examples assume model 2 is a local coding model.

```text
/models setup 2 32k gpu
/models start 2 128k gpu --thinking planning --dry-run
/models start 2 16k cpu --thinking off
/models start 2 64k gpu --kv q8_0 --dry-run
/models setup 2 32k gpu --kv q4_0 --gpu-layers 12
```

Setup with a model previews the settings and asks before loading in an interactive terminal. In a pipe it only
previews. The dry run prints the plan without initiating a model load, download or preference change. Thinking
accepts `off`, `on` and `planning`. A successful interactive setup remembers the context and device for that file.

### Cache and GPU settings

Managed GGUF setup accepts `--kv f16` (default), `q8_0` and `q4_0`. The quantized choices request Flash Attention
and set both key and value cache types. They require a compatible runtime, model and device. Check performance
and answer quality on your own work before keeping a change. `--gpu-layers N` requests a positive number
of layers up to the block count. The desktop offers quarter, half and three-quarter choices when available.
With neither flag, setup can reuse a remembered configuration. Supplying an advanced flag starts from the
defaults for the other flag. A CPU-only launch uses the standard cache settings.

The lower estimate includes all resident expert weights, even when a token uses a subset of experts.
The attention calculation uses KV heads and key/value widths. Explicit per-block head counts, recurrent
masks, shared KV layers, sliding-window masks and loop bounds refine it. Quantized blocks store a two-byte
scale with 32 values. On discrete GPUs partial offload estimates proportional weight and cache placement,
keeping the runtime workspace and selected projector on the GPU. Individual layers vary in size and llama.cpp
can place tensors differently. On Metal, moving layers to the CPU leaves total unified memory unchanged.

### Local calibration

The setup screen and command previews distinguish the recommended context, a possible tight fit and a
verified start. Verification means the server passed readiness at that configuration. It makes no prediction
about a full conversation. A previous start can be verified even when current memory availability is lower.

Mason stores up to 24 recent observations per configuration under `fit-history` in the data directory.
Only the past 30 days participate. The key includes model and shard paths, sizes and modification times,
the projector if attached, the runtime file version, device identity and cache/offload choices. Each record
contains the context, memory measurement when available and time. A context stepped down after an allocation
failure counts only at the size that started. GGUF draft and adapter launches on Windows are excluded.

For a known GGUF profile, the last two or three usable measurements at the same context must agree within
15 percent. Measurements outside 65 percent of the lower through 150 percent of the upper estimate are
ignored. A consistent group yields a range from 97 percent of the smallest observation to 110 percent of
the largest. Current headroom is checked separately. Windows and Linux use the change in GPU usage, which
can include other processes. macOS uses the model server's process footprint. Static catalog comparisons
remain estimates until a local file and launch configuration are available.

### Reading the estimate

For a known profile, the lower estimate includes weights, token cache and working memory. The upper estimate
adds allowances for runtime overhead. A likely fit leaves a reserve beyond that upper estimate. A tight fit
means the lower estimate fits but the full allowance and reserve may not. Larger manual choices remain possible.
An unknown cache layout cannot establish a likely fit from file size alone. Catalog sizes before download
are approximate. On macOS the comparison uses a share of unified memory, which CPU and GPU share.

For the tested Inkling 2 Mini GGUF, blocks 6 through 17 repeat three times. Eight global layers retain 128K
tokens each. Forty local layers retain 2,048 cells each with a 1,024-token window and 1,024-token microbatch.
With eight KV heads and 128-wide FP16 keys and values this yields 4,096 MiB of global cache and 320 MiB of
window cache. A single-slot llama.cpp b13034 CUDA launch confirmed those allocations. The measured startup
delta of 21.67 GiB includes memory outside the KV cache. Filling the context, concurrent workloads, different
runtimes and other cache formats can change the result.

## Original boards

Approved 2026-12-06 ("Build as drawn"): boards M1–M5 on the Models page of
https://claude.ai/artifact/3argEqcpbKcoWPu4ytKCHS. Windows, macOS, Linux and every `mason` CLI in the same pass. Sizes
follow `thread-first.md`; update/llama.cpp/readiness behaviour follows
`updates-models.md` (this page only draws it). Words on the boards are exact unless they are data (model names, sizes,
speeds, counts), which come from the PC, Hugging Face and Mason's records. Nothing is invented: a value Mason doesn't
know is left out, never estimated without saying "about".

## Frame

Opened from the sidebar `Models` row, in the centre. Header: `Models` (20 px semibold), then tabs (36 px, 2 px accent
underline on the selected one): **In use · Picks for this PC · Library `<n>` · Discover · Engines** (6 px accent dot
when a llama.cpp update is available). Content padding 24×32.

**Downloads button** at the right of the header, the same on every tab. It shows whenever a download exists — running,
queued, paused, needing attention, or finished within the last minute — and is hidden when there is none (cancelled
downloads and ones finished more than a minute ago don't count). It is a 28 px pill:
- while one runs or waits to start: a 44×4 accent bar and `Downloading <name> · <n>%` (that download's repository name
  and percent), followed by ` · +<k> more` when the button lists <k> other downloads;
- otherwise, the first that applies (running always wins, as the chip above): `Downloads · 1 needs attention` /
  `Downloads · <n> need attention`, then `Downloads · <n> paused` (`1 paused`, `2 paused`), then `Ready · <name>` (the
  latest that finished within the minute).

Clicking it opens the **Downloads flyout** (400 px wide, anchored under the button, right edges aligned), titled
`Downloads` (14 px semibold), one row per download the button counts, 14 px apart: `<name> <quant>` (12 px semibold) with
its actions at the right as links — `Pause` and `Cancel` while running or queued, `Resume` and `Cancel` when paused,
`Retry` and `Cancel` when it needs attention, `Ready · Use` (accent button, starts the model) in the minute after it
finished; under it a full-width bar (accent while downloading, green when ready, grey otherwise) and one muted 12 px
line: `<a> of <b> GB · <speed> · <n> min left` while bytes arrive, `<a> of <b> GB · <state>` otherwise (`Paused`, `Needs
attention`, …), `In the library · <size>` when ready. The flyout updates in place while open. Cancel deletes the
partial file.

A finished download whose model files were deleted (from the Library, or on disk while the drive is present) leaves the
queue: it is never shown as `Needs attention` or offered for retry. `Needs attention` is only for transfers that failed or
stopped partway.

Mapping from today: My models → In use + Library; Discover → Discover; Downloads → the header's Downloads button and flyout;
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
  record for files of this repo already on the PC); picture-reader checkbox with size (shown when the repository has a
  projector); files table (File, Size, On this PC, action): fit sentence with context and expected speed (`about <n>
  tok/s` only when Mason has a measured rate for a similar size on this PC), `BEST FIT` pill on one row (largest that
  fits all on the graphics card at 16k), `✓ On this PC`, `Download · <size incl. projector>` (accent on the best fit
  only), `Too large for this PC`.
- **File rows**: one row per quant in the repository, whether at the top level or in a folder (unsloth keeps `BF16/` in
  one); a split file (`-00001-of-0000n`) is one row with the size of all its parts. Never rows: projectors (`mmproj-*`,
  added to every row by the picture-reader checkbox, which takes the F16 one beside the weights or else at the top of
  the repository), prediction heads (`mtp-*`) and importance matrices (`imatrix*`). The File cell is the quant (`Q4_K_M`,
  `Q4_K_XL`, `IQ2_XXS`, `BF16`), keeping the file's `UD-` only when two rows would otherwise read the same; rows are
  ordered by size. A download in the queue never hides its row.
- **Queue state in the table**: a file that is in the download queue shows its state in On this PC instead of the fit
  sentence — `Downloading · <n>%` (accent), `Waiting to download`, `Paused`, `Needs attention` (amber) — and `—` in the
  action column; its actions are in the Downloads flyout. `✓ On this PC` is decided by the weights file, not the
  projector. The repository panel has no downloads list of its own: downloads live in the header's Downloads button.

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
