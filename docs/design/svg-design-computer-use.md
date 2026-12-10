# SVG models, live design and computer use

Status: plan, not approved (2026-12-10). We work through it one part at a time. Each part gets its own mockups and
spec before it is built (rule: design-then-match), and ships on Windows, macOS, Linux and `mason` together.

Research was done on 2026-12-10 from the model cards, repositories and official docs linked below. Anything marked
**unconfirmed** was not stated by a source and must be checked before it is built on.

Five parts were researched:

1. [SVG models](#1-svg-models): run SVG-writing models and say what they can do.
2. [Live rendering](#2-live-rendering-while-you-watch): SVG and HTML draw while the model writes them.
3. [Design work](#3-design-work-our-own-open-design--doop): Mason's own design flow, compatible with Open Design and doop.
4. [Computer-use models](#4-computer-use-models-dexter-and-friends): Dexter and other small GUI models.
5. [Computer-use audit](#5-computer-use-audit-against-claude-and-codex): Mason against Claude and Codex, and the gap list.

## Decisions (2026-12-10)

- **First: fix all 15 computer-use gaps (part 5).** Spec: `computer-use.md`.
- **Second: design work (parts 2 and 3), built natively.** What Open Design and doop can do becomes part of the Mason
  apps and `mason` itself, offered as tools to every model. **No code is reused from either project**; their file
  formats may be read for compatibility.
- **Parked: SVG models (part 1) and Dexter (part 4).** Baidu Unlimited-SVG, Qwen-SVG and Dexter may come back later;
  the research stays below so it need not be redone.

---

## 1. SVG models

### What exists today

| Model | Weights | Licence | In → out | Runs on |
| --- | --- | --- | --- | --- |
| **baidu/Unlimited-SVG** (2026-12-01) | Yes, 3B MoE (~0.5B active), built on DeepSeek-OCR | MIT | **Image → SVG only** | Transformers 4.46.3 (`trust_remote_code`), vLLM 0.33 with a patch, community GGUF + mmproj |
| **Qwen-SVG** (2026-12, tech report) | **No.** The repo holds two READMEs and a PDF; no Hugging Face repo, no licence | — | Text → SVG image, animation, calligraphy, and audio as `<cosine>` coefficients | Cannot run yet |
| StarVector 8B | Yes | Apache-2.0 | Image (+text) → SVG | Transformers |
| OmniSVG 1.1 4B/8B | Yes | Apache-2.0 (dataset CC BY-NC-SA) | Text/image → SVG | Own decoder: emits discretised SVG tokens, not plain text (**unconfirmed**) |
| Coder fine-tunes (e.g. SVGen-Qwen2.5-Coder-7B) | Yes, some GGUF | Mostly unstated | Text → SVG | llama.cpp as a normal chat model |

Sources: github.com/QwenLM/Qwen-SVG, huggingface.co/baidu/Unlimited-SVG, github.com/baidu/Unlimited-SVG,
huggingface.co/markldn/Unlimited-SVG-GGUF, huggingface.co/Xylolabs/Unlimited-SVG-GGUF,
huggingface.co/starvector/starvector-8b-im2svg, huggingface.co/OmniSVG/OmniSVG1.1_4B.

**Unlimited-SVG details that matter to us**

- Prompt is literally `<image> SVG:` with no system prompt; GGUF uses the `deepseek-ocr` chat template.
- Image prep: flatten transparency onto white, pad (not crop) to 2048×2048 on grey (127,127,127).
- Greedy by default; temperature 0–0.3 for diagrams and CAD, 0.5–0.8 for photos.
- Output can exceed 10K tokens; max_new_tokens 30000, context 32768. Take the first `<svg>…</svg>` and parse it as XML.
- llama.cpp: two GGUF cards disagree. One says recent mainline loads the `deepseek2-ocr` projector (Q8_0 3.1 GB +
  mmproj 825 MB); the other says stock llama.cpp fails with `unknown projector type: unlimitedsvg` and needs a patch.
  **Test on our bundled build before promising anything.**

**Qwen-SVG format details (from the demo SVGs in the README)**

- Plain SVG with `<defs>` and `<style>` first, CSS `@keyframes` for motion, shapes back to front. No SMIL, no script
  in the visual demos.
- Audio lives in `<metadata><audio xmlns="urn:audio-mdct" profile=… rate=…>`: rows of `<cosine bins="…">` (one MDCT
  frame each) and `<band>` noise envelopes, decoded by inline JavaScript into a WebAudio buffer. It plays only where
  scripts run. Read `profile` and `rate` from the file; the demo and README use different hop sizes.
- Not read yet: the 36 MB tech report PDF, the only source for sizes, prompts and benchmarks.

### Plan

- **Harness lane.** SVG is code the agent can put in a project (icons, illustrations, diagrams, traced logos), so an
  SVG model is an agent helper, not a picture generator. This is a change to harness-lane; it needs the user's OK.
- **A new helper job, "Draws SVG".** Like the visual verifier: the coding model calls a tool
  (`draw_svg {prompt?, image?, out_path}`) and the SVG model answers. Image-to-SVG models get the image path;
  text-to-SVG models get the prompt. Result is checked as XML, saved, and shown live (part 2).
- **Declared then proven, no name lists** (rule: declared-then-proven). What a model accepts comes from its declaration
  (vision from `/props` modalities or the mmproj; `pipeline_tag`). Whether it writes SVG is a **record**: the user
  picks a model for the job, Mason records valid / invalid SVG per run. We do not detect "SVG model" by name.
  *Open question:* neither card declares "outputs SVG" in a machine-readable way; Discover can only show it as
  "not tried yet" for this job.
- **Runtimes.** Unlimited-SVG through llama.cpp if our build loads it, otherwise the Python/Transformers path Mason
  already has. Per-model prompt and image prep come from the card text the user can see and edit, not hidden code.
- **Qwen-SVG:** watch for weights. Its output format is still supported by part 2 so any model writing it renders.

---

## 2. Live rendering while you watch

### Today

- Streaming reaches the UI at 30 fps on all three apps (Windows `MainWindow.LiveTurn.cs`, macOS `LiveRun.swift`,
  Linux `live_view.cpp`).
- A ```svg block is **only syntax-highlighted** (`CodeRichBlocks.cs:424`). A ```html block gets **Open**, which sends
  it to the Preview web view after it finishes. Nothing renders model-written SVG or HTML while it streams.
- Each app already has a web view: WebView2, WKWebView, WebKitGTK 6 (optional at build time on Linux).

### Plan

- **Inline SVG in the thread, drawn as it arrives.** On each flush, close any open tags in the partial SVG, parse it,
  and draw it. Shapes appear back to front as the model writes them. Unfinished `<use>` references draw nothing until
  their `<defs>` arrive, which is fine.
- **Sandboxed web view for anything with motion, scripts or audio.** CSS animation, `<foreignObject>` and the
  Qwen-SVG audio decoder need a script-capable view. Run it with no network, no file access, and a fresh origin.
  Audio plays only after the user presses play.
- **Files the agent writes update the Preview in place** (doop's approach: the agent appends HTML in chunks, the
  server pushes it every 80 ms, the page is patched rather than reloaded). Mason does it locally: watch the file the
  agent is writing and patch the Preview's document, keeping scroll position.
- **CLI:** write the SVG to `.mason/out/` as it streams, and print the path when complete (it cannot draw inline).
- **Safety:** SVG can carry `<script>`, event handlers and external `href`s. The inline path renders it as an image
  (no scripts); only the sandboxed view runs scripts.

Open question: native drawing per platform (Direct2D SVG, a Swift SVG renderer, librsvg on Linux) versus one web
view everywhere. Native matches true-native-platforms; the web view is the only option for script and audio.
Recommendation: native for still SVG inline, web view for animated or scripted SVG and HTML.

---

## 3. Design work: our own Open Design / doop

### What they are

| | **Open Design** (open-design.ai) | **doop** (doop.design) |
| --- | --- | --- |
| Licence | Apache-2.0 (`nexu-io/open-design`) | **AGPL-3.0** (`kgoedecke/doop`), name is a trademark |
| Shape | Electron app + local Node daemon; runs your agent CLI (Claude Code, Codex, OpenCode…) or your own key | Infinite canvas server; agents join through a remote MCP server |
| Output | HTML prototypes; export HTML, PDF, PNG, PPTX, MP4 | Live HTML frames; export PNG, PDF, PSD, Figma, Canva, HTML |
| Formats | `DESIGN.md` brand contract, `SKILL.md`, `tokens.css`, `manifest.json`, `open-design.json` | Frames as `designs/*.html`; components as `.html` + `.css` + `.json`; tokens as CSS variables |
| Agent hooks | stdio MCP (`od mcp install`), `od` CLI | 42 MCP tools (`create_frame`, `append_frame_html`, `get_frame_screenshot`, `get_comments`…), `doop` CLI, HTTP API with ETag |
| Live view | Sandboxed iframe re-rendered from one `<artifact>` block, or the real files | HTML pushed every 80 ms over WebSocket |
| Calls itself | "Best Open Source Claude Design Alternative" | "Closest thing to Claude Design for other agents" |

### Plan

- **Designs are files in the project.** `design/` holds `.html` and `.svg` frames, a `DESIGN.md` and `tokens.css`, so
  the coding agent edits them with its normal tools and git tracks them. We read Open Design's `DESIGN.md` and
  `tokens.css` and doop's token export, so a design system made in either works in Mason.
- **The loop:** the agent writes a frame → Preview updates live (part 2) → the agent screenshots it and checks it
  with the visual verifier → the user comments on an element in the Preview → the comments go back as one revision
  request. Mason already has the Preview element picker (`MainWindow.PreviewEvidence.cs`, macOS pick mode).
- **Variants:** several frames side by side, each from a helper on the same model (rule: helpers-background-design).
- **Interop, not a rebuild:** both products expose MCP servers. Mason's MCP settings can already add doop
  (`https://doop.design/mcp`) or Open Design's stdio server; check and document that it works.
- **No code reuse** from either project (decision 2026-12-10). Their file formats may be read for compatibility.
- **Tools for every model:** each design ability (create a frame, write it in chunks, screenshot it, read comments,
  read and set the design system, export) is a Mason tool any connected model can call, in the app and in `mason`.
- **Follow Claude and Codex** (rule: follow-codex-claude): check how Claude Design and Codex present design work
  before inventing a canvas. A canvas is the last thing to build, if at all.

---

## 4. Computer-use models: Dexter and friends

### Dexter-1-0.8B (SteelmanLabs, released 2026-12-10, Apache-2.0)

- Built from Holo-3.1-0.8B (Qwen3.5-0.8B base), changed to output **mouse movement, not text**.
- A fast "pointer" for a big planner: it takes one short instruction ("Click Apply in the Filters panel"), two frames
  200 ms apart, a crop around the cursor and 2 s of mouse history, and predicts a cursor position plus a gesture
  (move, hold, click, double, right, scroll) every ~133 ms, with a done / impossible status.
- Handles about 3 steps; not reliable at deciding it is finished; not a planner.
- **Runs only through its own server** (PyTorch on a 4090-class GPU, or MLX on Apple silicon with 700 ms+ latency):
  msgpack over `ws://host:8765/ws`. No llama.cpp, no chat template, no GGUF.
- **The protocol's platform value accepts only `macos` and `linux`**, and the only client is a Mac one. No Windows.
- Exposes an MCP server for the planner (`act` with steps `pointer`, `click`, `drag`, `move`, `scroll`, `type`,
  `key`, `wait`).
- Published results are planner + Dexter together (HardBench 92.1% at 120 s vs Claude Code 92.0% at 378 s).

Sources: huggingface.co/SteelmanLabs/Dexter-1-0.8B, steelmanlabs.com/blog/dexter-1-08b, github.com/Steelman-Labs/dexter.

### Others with the same job

| Model | Size | Licence | Output |
| --- | --- | --- | --- |
| Holo-3.1 (Hcompany) | 0.8B–35B | Apache-2.0 | Format not on the card (**unconfirmed**) |
| Fara-7B / Fara1.5 (Microsoft) | 7B; 4B–27B | MIT | JSON `computer_use` tool call, pixels on 1428×896 |
| UI-TARS-1.5-7B (ByteDance) | 7B | Apache-2.0 | Own action syntax (**unconfirmed**) |
| OpenCUA-7B | 7B | MIT | `pyautogui.click(x=…, y=…)` in resized-image pixels |

### Plan

- **One Mason computer-use tool set** (from part 5) is what the agent sees. Each model type gets an adapter that
  turns its answer into those actions: JSON tool call (Fara), pyautogui text (OpenCUA), Claude / OpenAI native
  computer tools for hosted models, and Dexter's stream.
- **Adapters are chosen by what the model declares or its card states, not by name** (rule: general-not-lists). If the
  format can't be read, the model is shown with "not for computer use yet" and why (harness-lane: show all).
- **Dexter as a helper, not the planner:** the coding model plans; Dexter is called for "point at and click X". Mason
  starts Dexter's server as an owned Python process (as it already does for Transformers models), only on macOS and
  Linux at first. Windows needs a Windows client and may not work at all because the model was trained on Mac and
  Linux screens; we test before promising it. This is a parity gap to state plainly, not a silent omission.
- **Records:** steps tried / worked per model in the existing Computer use job (`ModelRecords.cs`).

---

## 5. Computer-use audit against Claude and Codex

### Where Mason is today

- The user attaches **one window per session** (`/window N`). Three tools on all platforms: `desktop_observe` (read
  the accessibility tree), `desktop_visual` (a vision model looks at a picture of the window and proposes **one click
  or drag**), `desktop_act` (invoke or set a control).
- **Every action asks the user**, even in Auto. Before a click, the window is captured again and must match the
  picture the model saw. Points outside the picture are refused.
- Browser: `check_page` (scripted steps, no screenshot to the model) on all platforms; `computer_use` (DOM loop in
  headless Edge, up to 16 steps) **as a model tool on Windows only**. macOS and Linux have it only as a CLI script.

### What Claude and Codex do (2026-12)

- **Claude API** `computer_toolset_20260801`: 17 tools — screenshot, zoom, left/right/middle/double/triple click,
  drag, mouse move, mouse down/up, cursor position, scroll (direction + amount), type, key (with repeat), hold key,
  wait. Several calls per turn, stop at the first failure. Coordinates in screenshot pixels; 1024×768 to 1366×768
  recommended; the caller scales back.
- **Claude desktop / Claude Code:** per-app grant for the session plus a Denied list; app tiers fixed by type
  (browsers view-only, terminals and IDEs click-only, everything else full), enforced by checking the front app;
  other apps hidden while it works; one session controls the computer at a time; Esc stops it; screenshots
  downscaled automatically. Order of preference: connectors → shell → browser tools → computer use.
- **OpenAI** `computer` tool: batched `actions[]` (click with button, double click, drag path, move, scroll x/y,
  keypress, type, wait, screenshot; modifiers on mouse actions); `pending_safety_checks` the app must acknowledge;
  1440×900 or 1600×900 recommended.
- **Codex / ChatGPT computer use** (macOS and Windows): per-app approval with Always allow, saved in
  `config.toml`; will not drive terminals or itself, log in as administrator, or approve security prompts; asks
  before sensitive actions; user can stop or take over. Built-in browser with its own profile and per-site permissions.

Sources: platform.claude.com/docs/en/agents-and-tools/tool-use/computer-use-tool, code.claude.com/docs/en/computer-use,
developers.openai.com/api/docs/guides/tools-computer-use, learn.chatgpt.com/docs/computer-use.

### Gaps

| # | Gap | Claude / Codex | Mason | Platforms |
| --- | --- | --- | --- | --- |
| C1 | Whole-screen and multi-app work | Any granted app, screenshots of the screen | One attached window | all |
| C2 | Action set | type, key, scroll, move, right/middle/double/triple click, down/up, hold key, zoom, wait, cursor position | click and drag on a picture; invoke/set a control | all |
| C3 | Approvals | Per app for the session; tiers by app type; Denied list | Every action asks, even in Auto | all |
| C4 | Real input | OS-level input | Windows posts `WM_LBUTTON*` messages, which WinUI, Chromium and many apps ignore; should use `SendInput` | Windows |
| C5 | Screenshots | One documented size and scaling rule | Windows JPEG ≤1024×768; macOS PNG at 1 px per point (Retina detail lost); Linux full-size PNG | all differ |
| C6 | Wayland | — | No picture at all on Wayland (X11 `XGetImage` only); needs the xdg-desktop-portal ScreenCast and RemoteDesktop portals | Linux |
| C7 | Model answer | Native tool calls, schema-checked | Windows schema-checked; macOS and Linux parse free text | macOS, Linux |
| C8 | Accessibility data | Claude's app tools include an accessibility search (**seen in this app, not in public docs**) | Windows controls carry no value text | Windows |
| C9 | Batching | Several actions per turn, stop on first failure | One action per call | all |
| C10 | Stop and focus | Esc stops; other apps hidden; one controller at a time | No global stop key; no lock across sessions | all |
| C11 | Browser for the model | Screenshots, read page, find, scroll, keys | No screenshot to the model; no scroll, hover, keys, console | all |
| C12 | Browser computer use as a tool | — | Model tool on Windows only; CLI script on macOS and Linux | macOS, Linux parity |
| C13 | The acting model sees the screen | The model that acts looks at each screenshot itself | Even a coding model that reads images never gets the picture: a second call to a vision model describes it and proposes one point. (Mason connects only to model servers on this computer or the local network, so hosted Claude/OpenAI computer tools do not apply.) | all |
| C14 | Protected targets | Codex refuses terminals, itself, admin prompts; Claude limits terminals to click | No rule for terminals, Mason itself, or system security prompts | all |
| C15 | Clipboard, multiple displays | Claude reads/writes the clipboard, switches display | None | all |

Mason already leads on: the re-capture hash check before a click, refusing out-of-picture points, and
accessibility-first control (cheaper and more reliable than pixels for small models).

### Plan

1. Spec one tool set matching Claude's names and shapes (screenshot, zoom, the click family, drag, move, down/up,
   scroll, type, key, hold key, wait, cursor position) plus Mason's accessibility tools (observe, invoke, set, find).
   Every adapter in part 4 targets this set.
2. Access like Claude and Codex: grant per app for the session, tiers by app type decided from OS categories (not app
   name lists), a Denied list, front-app check before each action. Keep the re-capture check.
3. One screenshot rule on all three platforms (long edge and format), with scaling back to screen pixels and Retina
   handled.
4. Real input: `SendInput` on Windows, `CGEvent` on macOS (already), XTest on X11 and the RemoteDesktop portal on
   Wayland.
5. Schema-checked model answers on macOS and Linux, as on Windows.
6. Esc to stop, one controller at a time, hide other apps optionally.
7. Browser: give the model screenshots, scroll, keys and console; offer `computer_use` as a model tool on macOS and
   Linux.
8. A coding model that reads images gets the screenshot itself; the vision role only helps models that cannot see.
9. App and `mason` together: `/tools` and `/roles` explain computer use the same way the app does.

---

## Order

Set by the user on 2026-12-10: part 5, then parts 2 and 3. Parts 1 and 4 are parked.
